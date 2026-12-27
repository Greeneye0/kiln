// SPDX-License-Identifier: MIT
// kiln.ui.gamehud's rules without the game (src/services/ui_gamehud_core.h): a binding written into a record, what the
// game cannot draw, the bar Kiln hands the game and the screen's main bar. Run by test-ui-values.sh.
// The layouts below are test vectors in the shape sigdb gives (sigdb/symbols/client.d/ui-game-hud.json on 27054636).
#include <cstdio>
#include <cstdlib>
#include <cstring>

#include "ui_gamehud_core.h"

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
    if (g_failed) {
        std::fprintf(stderr, "ui_gamehud_test: %d failed\n", g_failed);
        return 1;
    }
    std::printf("ui_gamehud_test: passed\n");
    return 0;
}
