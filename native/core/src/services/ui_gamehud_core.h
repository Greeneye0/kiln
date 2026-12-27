// SPDX-License-Identifier: MIT
// kiln.ui.gamehud's rules without the game (abi/services/kiln_ui_gamehud.h; ui_native_gamehud.cpp gives them the game):
// a Kiln entry's binding written into a binding record, the bar Kiln's entries join (the screen's main bar), and the
// bar Kiln hands the game (its entries first, each a copy of a shown game entry with Kiln's label). Plain C++, no game
// memory and no clock of its own, so native/core/tests/ui_gamehud_test.cpp runs it on the build machine. Every layout
// number comes in from sigdb (ui/hint.*, ui/hintkey.*, ui/hintmouse.*, ui/hintpad.*: RecordLayout and EntryLayout).
// The record's reading is Greeneye's (MIT; The Worst Map Mod common/game_hints.h): a binding record holds the keyboard
// and mouse half (primary, then secondary) and the gamepad half; each combination is an operation and up to three
// modifier operations; an operation is a kind byte and the key's USB HID usage, the mouse button or the controller
// button. The game draws the half of the device in use.
#pragma once

#include <array>
#include <cstddef>
#include <cstdint>
#include <cstring>

#include "services/kiln_ui_gamehud.h"

namespace kiln::uivalues::gamehud {

// The UI tick sets the bit while the pointer is on an item. The card and chest draw their own smaller bars.
inline uint32_t select_hints(bool main, const KilnUiGameHint* hints, uint32_t count, KilnUiGameHint* out) {
    uint32_t n = 0;
    for (uint32_t i = 0; i < count; ++i)
        if (main || (hints[i].reserved & KILN_UI_GAMEHUD_ITEM_CARD)) out[n++] = hints[i];
    return n;
}

// The map edge and Shroud warning have no layout transform. Keep the original scope ids and array sizes.
struct HudEdits {
    KilnUiGameHudPartEdit scopes[KILN_UI_GAMEHUD_PART_COUNT]{};
    uint32_t count = 0;
    bool hide_edge = false;
    bool hide_message = false;

    bool split(const KilnUiGameHudPartEdit* edits, uint32_t n) {
        if ((n && !edits) || n > KILN_UI_GAMEHUD_PART_COUNT + 2) return false;
        count = 0;
        hide_edge = hide_message = false;
        for (uint32_t i = 0; i < n; ++i) {
            const auto& e = edits[i];
            if (e.id == KILN_UI_GAMEHUD_PART_MAP_EDGE || e.id == KILN_UI_GAMEHUD_PART_SHROUD_MESSAGE) {
                bool& hidden = e.id == KILN_UI_GAMEHUD_PART_MAP_EDGE ? hide_edge : hide_message;
                if (hidden || e.flags != KILN_UI_GAMEHUD_PART_HIDDEN || e.dx != 0 || e.dy != 0 || e.scale != 1 || e.reserved)
                    return false;
                hidden = true;
            } else {
                if (count == KILN_UI_GAMEHUD_PART_COUNT) return false;
                scopes[count++] = e;
            }
        }
        return true;
    }
};

// kiln_ui.h's modifier bits (Kiln's own numbers)
inline constexpr uint32_t kCtrl = 1, kShift = 2, kAlt = 4, kPadLB = 8, kPadRB = 16, kPadLT = 32, kPadRT = 64, kPadLS = 128, kPadRS = 256;
inline constexpr uint32_t kKeyMods = kCtrl | kShift | kAlt, kPadMods = kPadLB | kPadRB | kPadLT | kPadRT | kPadLS | kPadRS;
// kiln_ui.h KILN_UI_VK_PAD_* (Kiln's own numbers: 0x200 + the button's XInput bit)
// kiln-game-value: not a game value: Kiln's pad key codes (kiln_ui.h KILN_UI_VK_PAD_*)
inline constexpr uint32_t kPadFirst = 0x200, kPadLast = 0x211;
inline constexpr uint64_t kStaleMs = 250;  // a bar not drawn for this long is not on screen any more
// kiln-game-value: not a game value: Kiln's non-zero placeholder operation kind written only on stack copies for a key
// or button without a cap so ActionHint and doActionBindingInputHint keep the entry; hide_glyph skips drawing the cap.
inline constexpr uint8_t kNoCapKind = 0xFE;

// The game's binding record, every number from sigdb.
struct RecordLayout {
    int64_t size = 0;                     // ui/hint.binding_size
    int64_t keys = 0, pads = 0;           // ui/hintkey.keys, ui/hintkey.pads: the primary combinations
    int64_t combo = 0, op = 0;            // ui/hintkey.combo, ui/hintkey.op
    int64_t kind_key = 0, kind_mouse = 0, kind_pad = 0;
    int64_t key_code = 0, mouse_code = 0, pad_code = 0;
    int64_t mouse_middle = 0, mouse_x1 = 0, mouse_x2 = 0;
    // ui/hintpad.* in the order of KILN_UI_VK_PAD_UP.. (up, down, left, right, menu, view, ls, rs, lb, rb, -, -, a, b, x,
    // y, lt, rt): 0 for the two codes kiln_ui.h leaves out
    std::array<int64_t, 18> pad{};
};

// The record's operations fit: both halves (two combinations each, primary and secondary) inside the record, the
// keyboard's before the gamepad's, and each operation's fields inside an operation.
inline bool fits(const RecordLayout& l) {
    if (l.size <= 0 || l.size > 0x1000 || l.op <= 0 || l.combo < 4 * l.op || l.keys < 0) return false;
    if (l.keys + 2 * l.combo > l.pads || l.pads + 2 * l.combo > l.size) return false;
    if (l.key_code < 1 || l.key_code + 2 > l.op || l.mouse_code < 1 || l.mouse_code + 4 > l.op || l.pad_code < 1 ||
        l.pad_code + 1 > l.op)
        return false;
    for (int64_t k : {l.kind_key, l.kind_mouse, l.kind_pad})
        if (k <= 0 || k > 0xFF || k == kNoCapKind) return false;
    for (int64_t b : {l.mouse_middle, l.mouse_x1, l.mouse_x2})
        if (b <= 0) return false;
    for (size_t i = 0; i < l.pad.size(); ++i)
        if (l.pad[i] < 0 || l.pad[i] > 0xFF) return false;
    return true;
}

// The USB HID usage of a Windows virtual key (the usage the game names a key by, after Greeneye); 0: none here.
// kiln-game-value: not a game value: USB HID Usage Tables (keyboard page 0x07) and Windows virtual-key codes, both public standards
inline uint16_t vk_to_hid(uint32_t vk) {
    if (vk >= 'A' && vk <= 'Z') return static_cast<uint16_t>(0x04 + vk - 'A');
    if (vk >= '1' && vk <= '9') return static_cast<uint16_t>(0x1e + vk - '1');
    if (vk == '0') return 0x27;
    // kiln-game-value: not a game value: Windows VK_F1..VK_F12 and HID F1..F12
    if (vk >= 0x70 && vk <= 0x7B) return static_cast<uint16_t>(0x3a + vk - 0x70);
    // kiln-game-value: not a game value: Windows VK_F13..VK_F24 and HID F13..F24
    if (vk >= 0x7C && vk <= 0x87) return static_cast<uint16_t>(0x68 + vk - 0x7C);
    // kiln-game-value: not a game value: Windows VK_NUMPAD1..9 and HID keypad 1..9
    if (vk >= 0x61 && vk <= 0x69) return static_cast<uint16_t>(0x59 + vk - 0x61);
    struct Pair {
        uint16_t vk, hid;
    };
    // kiln-game-value: not a game value: Windows virtual-key codes and their USB HID keyboard usages
    static constexpr Pair kKeys[] = {
        {0x0D, 0x28}, {0x1B, 0x29}, {0x08, 0x2a}, {0x09, 0x2b}, {0x20, 0x2c}, {0xBD, 0x2d}, {0xBB, 0x2e}, {0xDB, 0x2f},
        {0xDD, 0x30}, {0xDC, 0x31}, {0xBA, 0x33}, {0xDE, 0x34}, {0xC0, 0x35}, {0xBC, 0x36}, {0xBE, 0x37}, {0xBF, 0x38},
        {0x14, 0x39}, {0x2C, 0x46}, {0x91, 0x47}, {0x13, 0x48}, {0x2D, 0x49}, {0x24, 0x4a}, {0x21, 0x4b}, {0x2E, 0x4c},
        {0x23, 0x4d}, {0x22, 0x4e}, {0x27, 0x4f}, {0x25, 0x50}, {0x28, 0x51}, {0x26, 0x52}, {0x90, 0x53}, {0x6F, 0x54},
        {0x6A, 0x55}, {0x6D, 0x56}, {0x6B, 0x57}, {0x60, 0x62}, {0x6E, 0x63}, {0xE2, 0x64}, {0x11, 0xe0}, {0x10, 0xe1},
        {0x12, 0xe2}, {0xA2, 0xe0}, {0xA0, 0xe1}, {0xA4, 0xe2}, {0xA3, 0xe4}, {0xA1, 0xe5}, {0xA5, 0xe6},
    };
    for (const Pair& k : kKeys)
        if (k.vk == vk) return k.hid;
    return 0;
}

// kiln-game-value: not a game value: USB HID usages of left Ctrl, Shift and Alt (keyboard page 0x07)
inline constexpr uint16_t kHidCtrl = 0xe0, kHidShift = 0xe1, kHidAlt = 0xe2;
// kiln-game-value: not a game value: Windows VK_MBUTTON, VK_XBUTTON1, VK_XBUTTON2 (kiln_ui.h's mouse codes)
inline constexpr uint32_t kVkMiddle = 0x04, kVkX1 = 0x05, kVkX2 = 0x06;

// The game's number of a mouse button Kiln binds (the middle and side buttons), 0: none.
inline int64_t mouse_button(uint32_t vk, const RecordLayout& l) {
    return vk == kVkMiddle ? l.mouse_middle : vk == kVkX1 ? l.mouse_x1 : vk == kVkX2 ? l.mouse_x2 : 0;
}

// The game's number of a controller button (KILN_UI_VK_PAD_*), 0: none.
inline int64_t pad_button(uint32_t vk, const RecordLayout& l) {
    return vk >= kPadFirst && vk <= kPadLast ? l.pad[vk - kPadFirst] : 0;
}

inline int popcount(uint32_t v) {
    int n = 0;
    for (; v; v &= v - 1) ++n;
    return n;
}

// The game can draw the entry's keyboard half: a key it has a usage for (or a middle or side mouse button), with Ctrl,
// Shift or Alt only.
inline bool key_ok(const KilnUiGameHint& h, const RecordLayout& l) {
    return h.key && !(h.key_mods & ~kKeyMods) && (vk_to_hid(h.key) || mouse_button(h.key, l));
}

// The game can draw the entry's controller half: a button it numbers, at most three held buttons (a combination has three
// modifier operations).
inline bool pad_ok(const KilnUiGameHint& h, const RecordLayout& l) {
    return h.pad && !(h.pad_mods & ~kPadMods) && pad_button(h.pad, l) && popcount(h.pad_mods) <= 3 &&
           (!(h.pad_mods & kPadLS) || pad_button(0x206, l)) && (!(h.pad_mods & kPadRS) || pad_button(0x207, l));
}

namespace detail {
inline void put_u8(uint8_t* p, int64_t v) { p[0] = static_cast<uint8_t>(v); }
inline void put_key(uint8_t* op, const RecordLayout& l, uint16_t hid) {
    put_u8(op, l.kind_key);
    std::memcpy(op + l.key_code, &hid, sizeof hid);
}
inline void put_pad(uint8_t* op, const RecordLayout& l, int64_t button) {
    put_u8(op, l.kind_pad);
    put_u8(op + l.pad_code, button);
}
}  // namespace detail

// Writes h's binding into the record (l.size bytes): both halves cleared (primary and secondary), then the keyboard's
// primary combination (the key, its modifiers after it) and the gamepad's (the main button, the held buttons after it,
// triggers first, as Greeneye writes them), each where the game can draw it (key_ok, pad_ok). When allow_nocap is true
// and a half has a key or button set that the game has no cap for (h.key != 0 with !key_ok, or h.pad != 0 with
// !pad_ok), that half's primary operation kind is set to kNoCapKind so ActionHint does not skip the entry and
// ActionHintDrawCall can hide the cap and draw the label alone; otherwise an un-drawable half stays empty. The action's
// own fields (between and after the halves) are left as they are. False (nothing written) when the layout does not fit.
inline bool write_record(uint8_t* rec, const RecordLayout& l, const KilnUiGameHint& h, bool allow_nocap = false) {
    if (!rec || !fits(l)) return false;
    std::memset(rec + l.keys, 0, static_cast<size_t>(2 * l.combo));
    std::memset(rec + l.pads, 0, static_cast<size_t>(2 * l.combo));
    if (key_ok(h, l)) {
        uint8_t* combo = rec + l.keys;
        if (const int64_t button = mouse_button(h.key, l)) {
            detail::put_u8(combo, l.kind_mouse);
            const uint32_t b = static_cast<uint32_t>(button);
            std::memcpy(combo + l.mouse_code, &b, sizeof b);
        } else {
            detail::put_key(combo, l, vk_to_hid(h.key));
        }
        uint8_t* mod = combo + l.op;
        for (auto [bit, hid] : {std::pair{kCtrl, kHidCtrl}, std::pair{kShift, kHidShift}, std::pair{kAlt, kHidAlt}})
            if (h.key_mods & bit) {
                detail::put_key(mod, l, hid);
                mod += l.op;
            }
    } else if (allow_nocap && h.key) {
        detail::put_u8(rec + l.keys, kNoCapKind);
    }
    if (pad_ok(h, l)) {
        uint8_t* combo = rec + l.pads;
        detail::put_pad(combo, l, pad_button(h.pad, l));
        uint8_t* mod = combo + l.op;
        // KILN_UI_VK_PAD_LT, _RT, _LB, _RB, _LS, _RS
        // kiln-game-value: not a game value: Kiln's own pad key codes (kiln_ui.h KILN_UI_VK_PAD_*)
        for (auto [bit, vk] : {std::pair{kPadLT, 0x210u}, std::pair{kPadRT, 0x211u}, std::pair{kPadLB, 0x208u},
                               std::pair{kPadRB, 0x209u}, std::pair{kPadLS, 0x206u}, std::pair{kPadRS, 0x207u}})
            if (h.pad_mods & bit) {
                detail::put_pad(mod, l, pad_button(vk, l));
                mod += l.op;
            }
    } else if (allow_nocap && h.pad) {
        detail::put_u8(rec + l.pads, kNoCapKind);
    }
    return true;
}

// A bar entry, every number from sigdb.
struct EntryLayout {
    int64_t size = 0;           // ui/hint.size (the bar's stride)
    int64_t flags = 0;          // ui/hint.flags
    int64_t template_bits = 0;  // ui/hint.template_bits
    int64_t text = 0;           // ui/hint.text: {utf8, length, fnv1a64}
    int64_t text_flag = 0;      // ui/hint.text_flag
};

struct TextView {  // the game's string view (as kiln.ui.values' text::GameText)
    const char* utf8;
    uint64_t len;
    uint64_t fnv;
};
// kiln-game-value: sigdb ui/hint.text (the view must fit the entry: fits(EntryLayout) checks text + 24 <= ui/hint.size)
static_assert(sizeof(TextView) == 24);

inline bool fits(const EntryLayout& l) {
    return l.size > 0 && l.size <= 0x400 && l.flags > 0 && l.flags < l.size && l.template_bits > 0 &&
           l.template_bits <= 0xFF && l.text > 0 && l.text + static_cast<int64_t>(sizeof(TextView)) <= l.size &&
           l.text_flag > 0 && l.text_flag < l.size &&
           (l.text_flag < l.text || l.text_flag >= l.text + static_cast<int64_t>(sizeof(TextView))) &&
           l.flags != l.text_flag && (l.flags < l.text || l.flags >= l.text + static_cast<int64_t>(sizeof(TextView)));
}

// The game's hash of a text: FNV-1a 64 over signed bytes (as kiln.ui.values' text::fnv64).
inline uint64_t fnv64(const char* p, size_t n) {
    uint64_t h = 0xcbf29ce484222325ull;
    for (size_t i = 0; i < n; ++i) {
        h ^= static_cast<uint64_t>(static_cast<int64_t>(static_cast<int8_t>(p[i])));
        h *= 0x100000001b3ull;
    }
    return h;
}

// The entry Kiln copies: the first whose flags hold every template bit (shown and enabled; Greeneye's (flags & 7) == 7);
// -1: none.
inline int template_entry(const uint8_t* entries, uint64_t count, const EntryLayout& l) {
    if (!entries || !fits(l)) return -1;
    const auto bits = static_cast<uint8_t>(l.template_bits);
    for (uint64_t i = 0; i < count && i < KILN_UI_GAMEHUD_BAR_MAX; ++i)
        if ((entries[i * l.size + l.flags] & bits) == bits) return static_cast<int>(i);
    return -1;
}

// The bar Kiln hands the game, into out (room for KILN_UI_GAMEHUD_BAR_MAX entries of l.size): Kiln's entries first (a
// copy of entries[tmpl] each, its label at l.text with the text flag set), then the game's as they came. The game's
// entries all go in; Kiln's only as many as fit in KILN_UI_GAMEHUD_BAR_MAX. *kiln = Kiln's entries written. The
// labels must stay where they are while the game draws the bar. Returns the bar's entry count (0: nothing to do, the
// caller leaves the game's bar alone).
inline uint64_t combine(uint8_t* out, const uint8_t* entries, uint64_t count, int tmpl, const EntryLayout& l,
                        const TextView* labels, uint32_t n, uint32_t* kiln) {
    *kiln = 0;
    if (!out || !entries || !fits(l) || tmpl < 0 || static_cast<uint64_t>(tmpl) >= count || !n ||
        count >= KILN_UI_GAMEHUD_BAR_MAX)
        return 0;
    const auto stride = static_cast<size_t>(l.size);
    uint64_t room = KILN_UI_GAMEHUD_BAR_MAX - count;
    if (n > KILN_UI_GAMEHUD_HINTS_MAX) n = KILN_UI_GAMEHUD_HINTS_MAX;
    const uint32_t mine = static_cast<uint32_t>(n < room ? n : room);
    for (uint32_t i = 0; i < mine; ++i) {
        uint8_t* e = out + i * stride;
        std::memcpy(e, entries + static_cast<size_t>(tmpl) * stride, stride);
        std::memcpy(e + l.text, &labels[i], sizeof(TextView));
        e[l.text_flag] = 1;
    }
    std::memcpy(out + mine * stride, entries, static_cast<size_t>(count) * stride);
    *kiln = mine;
    return mine + count;
}

// The screen's main bar: a screen can draw more than one hint bar a frame (the inventory's own, and an item card's
// under the pointer). Kiln's entries join the bar with the most game entries among those drawn in the last kStaleMs,
// told apart by their call site (the return address of the bar's call); a tie goes to the call site seen first.
class MainBar {
public:
    // A bar drawn now from `site` with `count` game entries: true when it is the main one.
    bool drawn(uintptr_t site, uint64_t count, uint64_t now_ms) {
        Seen* mine = nullptr;
        Seen* oldest = &seen_[0];
        for (Seen& s : seen_) {
            if (s.site == site) mine = &s;
            if (s.at < oldest->at) oldest = &s;
        }
        if (!mine) {
            mine = oldest;
            mine->site = site;
            mine->first = ++order_;
        }
        mine->count = count;
        mine->at = now_ms ? now_ms : 1;
        for (const Seen& s : seen_) {
            if (&s == mine || !s.site || now_ms - s.at > kStaleMs) continue;
            if (s.count > count || (s.count == count && s.first < mine->first)) return false;
        }
        return true;
    }

private:
    struct Seen {
        uintptr_t site = 0;
        uint64_t count = 0, at = 0, first = 0;
    };
    std::array<Seen, 8> seen_{};
    uint64_t order_ = 0;
};

}  // namespace kiln::uivalues::gamehud
