// SPDX-License-Identifier: MIT
// Private kiln.emf.window v1 between the bundled Lua host and kiln-emf: a mod window in the game's look (kiln#417), with
// a second pane, list-row texts and a text box. No addition to EmfApi: upstream EMF's table, EmfWindowDef, EmfUiWidget
// and EmfUiEvent stay as they are. kiln-emf hands the table to lua.dll's export kiln_emf_window_v1 before emf_mod_load,
// so a script knows at its first line whether it has it. On EMF's own core, or a Kiln without it, the table is absent
// and the Lua host draws the same window the plain way (window_open).
#pragma once
#include <atomic>
#include <cstddef>
#include <cstdint>

#include "emf/emf_api.h"

namespace emf::lua {
constexpr uint32_t kWindowLookPlain = 0, kWindowLookGame = 1;
// kiln-game-value: not a game value: bit flags of the private kiln.emf.window v1 table between kiln-emf and lua.dll.
constexpr uint32_t kWindowLooksGame = 0x1;       // WindowLookApi::looks bit: this core knows the game look
// kiln-game-value: not a game value: bit flag of the private kiln.emf.window v1 table between kiln-emf and lua.dll.
constexpr uint32_t kWindowLooksGameShown = 0x2;  // and a window opened now is drawn in it

// What a row has beyond its EmfUiWidget; one per widget, in the widgets' order. Strings may be NULL (none).
struct WindowLookRow {
    const char* subtitle;  // a list row's second line; a heading's caption
    const char* trailing;  // a list row's right-hand text; a captioned separator's
    const char* badge;     // a list row's badge
    const char* hint;      // a text box's placeholder
    uint32_t input;        // 1: the widget (EMF_UI_TEXT with a key) is a text box holding `text`
    uint32_t max;          // a text box's longest text in characters (0: 64), 1..256
};
// kiln-game-value: not a game value: the private kiln.emf.window v1 layouts shared by kiln-emf and lua.dll.
static_assert(sizeof(WindowLookRow) == 40 && offsetof(WindowLookRow, input) == 32);

// A text box's confirmed text, on the window's world thread as its EmfUiCallback is; `user` is the EmfWindowDef's.
using WindowInputCallback = void (*)(EmfWorld* world, const char* window, const char* key, const char* text, void* user);

struct WindowLookDef {
    uint32_t size;                    // sizeof(WindowLookDef)
    uint32_t look;                    // kWindowLook*
    const char* counter;              // small text beside the left pane's head, or NULL
    const WindowLookRow* rows;        // def->count entries for def->widgets, or NULL (none has any)
    const EmfUiWidget* detail;        // the right pane's widgets (stride sizeof(EmfUiWidget)), or NULL
    const WindowLookRow* detail_rows; // detail_count entries, or NULL
    uint32_t detail_count;            // 0..256
    uint32_t actions_count;           // 0..16
    const EmfUiWidget* actions;       // buttons pinned to the bottom of the right pane (of the one pane without a
                                      // detail), or NULL; every one EMF_UI_BUTTON with a key
    WindowInputCallback input;        // NULL: no text box may be given
};
// kiln-game-value: not a game value: the private kiln.emf.window v1 layouts shared by kiln-emf and lua.dll.
static_assert(sizeof(WindowLookDef) == 64 && offsetof(WindowLookDef, actions) == 48 && offsetof(WindowLookDef, input) == 56);

struct WindowLookApi {
    uint32_t size, version;  // sizeof(WindowLookApi), 1
    // kWindowLooks* bits. Game: this core takes `look`, also on a dedicated server, where no window opens. GameShown:
    // a window opened now is drawn in it (not on a dedicated server, with the overlay off, or while Kiln's game UI is
    // not drawing: the plain window is drawn then, whatever `look`).
    uint32_t (*looks)();
    // EmfApi::window_open and window_update with what the plain definition cannot say. Refused with false (logged) as
    // they are, and for a bad `more`. A window opened here is the mod's one window, as one opened by window_open is.
    bool (*open)(const EmfWindowDef* def, const WindowLookDef* more);
    bool (*update)(const EmfWindowDef* def, const WindowLookDef* more);
};
// kiln-game-value: not a game value: the private kiln.emf.window v1 table layout shared by kiln-emf and lua.dll.
static_assert(sizeof(WindowLookApi) == 32);

inline std::atomic<const WindowLookApi*> g_window_look{nullptr};
inline const WindowLookApi* window_look() {  // whole and of this version
    const WindowLookApi* t = g_window_look.load(std::memory_order_acquire);
    return t && t->size >= sizeof(WindowLookApi) && t->version == 1 && t->looks && t->open && t->update ? t : nullptr;
}
}  // namespace emf::lua
