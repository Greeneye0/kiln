// SPDX-License-Identifier: MIT
// ui-window-input-test.exe: kiln.ui's production window procedure (input.cpp, wndproc_chain.h) on a message-only window
// under Wine, no display: subscribe_window_input (kiln_ui.h v5). Run by native/services/ui/tests/test-window-input-wine.sh.
//
// The "game" is this exe's own window procedure; it logs every message it gets. WM_INPUT carries made-up HRAWINPUT
// values that this exe's import of GetRawInputData (patched below; input.cpp is linked into this exe) answers with
// RAWINPUT records of the test's choice. Messages are sent with SendMessageW from the window's own thread, as the
// game's message loop would dispatch them. Checks:
//   - every record of each kind arrives once, unchanged and in the window's order (raw keys, window keys, raw and
//     message mouse buttons, focus loss), and nothing else does (characters, motion, the wheel);
//   - the game's procedure and Kiln's own key handling get exactly what they get without a subscriber, also while Kiln
//     captures input (menu open, the wheel) and for a key a Kiln binding consumes, and those records still arrive;
//   - one focus loss (WM_ACTIVATEAPP 0 and WM_KILLFOCUS) gives one record;
//   - one press counts once whatever the focus does (key_hold.h): a press's own key message or a repeat after a focus
//     loss is no second press, a press queued before the focus's return counts, an older queued repeat does not, a key
//     let go while away is not held once the focus is back (GetAsyncKeyState is the test's);
//   - unsubscribe stops delivery, waits for a call in flight on the window thread, works from inside the callback;
//     a faulting subscriber is removed and the others go on;
//   - the middle and side buttons and the wheel as key presses (mouse_press.h, since 0.2.0-dev.27): a raw record and
//     the message of the same notch or click give ONE press, in either order; a high-resolution wheel's small deltas
//     add up to one press per notch; a chord a key subscriber takes is kept from the game (record and message), one it
//     does not take passes; while Kiln captures input the press comes with captured 1 and the game gets nothing; over a
//     Kiln panel the wheel is the panel's; the left and right buttons are never presses; take_pressed_key stays
//     keyboard only; key_name names them; only subscribe_key_ex(KILN_UI_KEYS_MOUSE) subscribers get mouse presses
//     (keys.cpp, linked here): a subscribe_key subscriber gets none and cannot take one, and with no mouse subscriber
//     the mouse reaches the game untouched.
//   - kiln.ui.input (0.2.0-dev.31.13, input_own.cpp linked here): a press an owning subscriber takes is its own until the
//     release, for a key (raw record and key message, its repeats), the right button (Blueprint's gesture: message only,
//     raw record + message twins, a release record with motion), the middle button and a pad's button: the game gets
//     none of the press, its repeats or its release, and the button's MK_* bit leaves the game's mouse messages while
//     held; the pointer and key subscribers are not asked; focus loss, unsubscribe and a world change (a fake
//     kiln.client) end it; Alt+F4 and a mixed raw record without the GetRawInputData hook (stuck-press guard) let the
//     release reach the game; an owner that passes changes nothing; a faulting owner is removed.
//   - a key press a module of this process sends (SendInput, keybd_event: Kiln's hooks, text_keep.h) while a Kiln text
//     field has the keyboard types nothing into it, nor reaches it as a key; the player's own press of that key right
//     after does, as does input from no device that was not sent from this process, and a press sent while no field had
//     the keyboard.
// Lines: "PASS ...", "FAIL ...". Exit code 0 = no FAIL.
#include <windows.h>

#include <algorithm>
#include <atomic>
#include <cmath>
#include <cstdarg>
#include <cstdio>
#include <cstring>
#include <functional>
#include <mutex>
#include <string>
#include <thread>
#include <utility>
#include <vector>

#include "key_names.h"
#define DIRECTINPUT_VERSION 0x0800
#include "dinput_pad.h"
#include "services/kiln_caps.h"
#include "services/kiln_client.h"
#include "services/kiln_gate_functions.h"
#include "services/kiln_hooks.h"
#include "services/kiln_client_game_input.h"
#include "services/kiln_playerstate.h"
#include "services/kiln_ui.h"
#include "services/kiln_ui_input.h"
#include "ui.h"
#include "raw_input_source.h"
#include "backends/imgui_impl_win32.h"
#include "imgui.h"
#include "imgui_internal.h"
#include "safetyhook.hpp"
#include <dinput.h>
#include <greeneye/jumppatch.h>

// ---- what input.cpp needs from ui.cpp ----
namespace kui {
const KilnApi* g_api = nullptr;
KilnOwner g_owner = 0;
std::atomic<uint32_t> g_demand{0}, g_interactive{0}, g_render_demand{0}, g_hover_panels{0}, g_footer_demand{0}, g_graphics_demand{0};
std::atomic<bool> g_menu_open{false}, g_text_input{false}, g_want_mouse{false}, g_wheel_active{false}, g_page_capture{false};
std::atomic<bool> g_overlay_failed{false};  // ui.cpp: the overlay turned off during the session (never here)
std::atomic<bool> g_menu_fell_back{false};  // overlay_guard.cpp: Kiln's menu fell back to the game's own rows (never here)
std::atomic<uint32_t> g_chat_completion_demand{0};  // chat_input_probe.cpp: chat Tab completion's overlay demand (never here)
std::atomic<uint32_t> g_chat_click_demand{0};       // chat_click.cpp: clickable chat lines' overlay demand (never here)
std::atomic<uint64_t> g_texture_due_ms{UINT64_MAX};  // render_texture.cpp: kiln.render's next capture (none here; want_draw)
std::atomic<uint32_t> g_faces_demand{0};             // faces.cpp: kiln.render's world face batches (none here; want_draw)
void vk_display_message(HWND, uint32_t, uint64_t) {}  // vk.cpp: Kiln's looks follow a display change (no swapchain here)
std::atomic<HWND> g_hwnd{nullptr};  // input_poll_window's (drawing off); never called here
thread_local CallbackLifetime* t_callback = nullptr;
int g_errors = 0;
std::atomic<int> g_pads_later{0};  // kiln.log says that the DualSense's hook is not there yet (dinput_pad_install)
void logf(int, const char* fmt, ...) {
    char b[1024];
    va_list a;
    va_start(a, fmt);
    std::vsnprintf(b, sizeof b, fmt, a);
    va_end(a);
    if (std::strstr(b, "a DualSense does not reach Kiln's screens and mods yet")) ++g_pads_later;
    std::printf("KILN: %s\n", b);
}
void set_error(const char* fmt, ...) {
    char b[256];
    va_list a;
    va_start(a, fmt);
    std::vsnprintf(b, sizeof b, fmt, a);
    va_end(a);
    std::printf("KILN ERROR: %s\n", b);
    ++g_errors;
}
uint64_t now_ms() { return GetTickCount64(); }
void theme_set_pad_family(uint32_t) {}  // theme.cpp (kiln.ui.theme's CURRENT pad glyphs; input_replay calls it)
KilnHandle next_handle() {
    static std::atomic<KilnHandle> h{1};
    return h++;
}
// Kiln's own key handling (the menu key, bindings, the wheel): what reaches it, and one key it consumes (with these
// modifiers only, unless g_consume_mods is ~0u). The real key subscribers (keys.cpp: subscribe_key, subscribe_key_ex)
// get it after, as in ui.cpp.
std::vector<std::string> g_kiln_keys;
uint32_t g_consume_vk = 0, g_consume_mods = ~0u;
bool dispatch_key(const KilnUiKey& k, bool mouse) {
    char b[96];
    std::snprintf(b, sizeof b, "vk=%u scan=%x mods=%u down=%u repeat=%u captured=%u", k.vk, k.scan, k.mods, k.down, k.repeat,
                  k.captured);
    g_kiln_keys.push_back(b);
    const bool subscribers = keys_dispatch(k, mouse);
    return subscribers || (k.down && k.vk == g_consume_vk && (g_consume_mods == ~0u || k.mods == g_consume_mods));
}
// bugs-1206: owner_retire.cpp's other lists (ui.cpp, game.cpp, render.cpp, wheel.cpp, outline.cpp are not linked here):
// what the owner-retiring observer asked of them
std::vector<std::string> g_retired;
void frame_owner_retired(KilnOwner o) { g_retired.push_back("frame " + std::to_string(o)); }
void game_owner_retired(KilnOwner o) { g_retired.push_back("game " + std::to_string(o)); }
void render_owner_retired(KilnOwner o) { g_retired.push_back("render " + std::to_string(o)); }
void wheel_owner_retired(KilnOwner o) { g_retired.push_back("wheel " + std::to_string(o)); }
void native_pass_owner_retired(KilnOwner o) { g_retired.push_back("native_pass " + std::to_string(o)); }
void sessions_owner_retired(KilnOwner o) { g_retired.push_back("sessions " + std::to_string(o)); }
KilnResult KILN_CALL outline_clear(KilnOwner o) {
    g_retired.push_back("outline " + std::to_string(o));
    return KILN_OK;
}
// game.cpp (not linked here): the game's screen as kiln.ui.input's shares read it, the test's choice
KilnUiScreen g_test_screen{};
KilnResult game_screen(KilnUiScreen* out) {
    *out = g_test_screen;
    return KILN_OK;
}
int g_hud_asks = 0;  // the share code's reads of the screen: none until a mod takes a share
int64_t game_ingame_hud() { ++g_hud_asks; return 1; }  // keen::HudScreenType InGame
}  // namespace kui

namespace {

int g_fails = 0, g_checks = 0;
void check(bool ok, const char* what, ...) {
    char b[2048];
    va_list a;
    va_start(a, what);
    std::vsnprintf(b, sizeof b, what, a);
    va_end(a);
    std::printf("%s %s\n", ok ? "PASS" : "FAIL", b);
    ++g_checks;
    if (!ok) ++g_fails;
}

// ---- the game: a window procedure of this exe that logs what it gets ----
HWND g_win = nullptr;
std::vector<std::string> g_game;
bool interesting(UINT m) {
    return m == WM_INPUT || (m >= WM_KEYFIRST && m <= WM_KEYLAST) || (m >= WM_MOUSEFIRST && m <= WM_MOUSELAST) ||
           m == WM_SETFOCUS || m == WM_KILLFOCUS || m == WM_ACTIVATEAPP;
}
LRESULT CALLBACK game_proc(HWND h, UINT m, WPARAM w, LPARAM l) {
    if (interesting(m)) {
        char b[160];
        std::snprintf(b, sizeof b, "%04x %llx %llx", m, static_cast<unsigned long long>(w), static_cast<unsigned long long>(l));
        if (m == WM_INPUT) {  // as the game does: read the record (the handle differs from run to run, its record not)
            alignas(8) unsigned char data[256];
            UINT size = sizeof data;
            if (GetRawInputData(reinterpret_cast<HRAWINPUT>(l), RID_INPUT, data, &size, sizeof(RAWINPUTHEADER)) != static_cast<UINT>(-1)) {
                const auto* ri = reinterpret_cast<const RAWINPUT*>(data);
                if (ri->header.dwType == RIM_TYPEKEYBOARD)
                    std::snprintf(b, sizeof b, "00ff keyboard %x %x %x", ri->data.keyboard.MakeCode, ri->data.keyboard.Flags, ri->data.keyboard.VKey);
                else
                    std::snprintf(b, sizeof b, "00ff mouse %x %ld %ld %d", ri->data.mouse.usButtonFlags, ri->data.mouse.lLastX,
                                  ri->data.mouse.lLastY, static_cast<SHORT>(ri->data.mouse.usButtonData));
            }
        }
        g_game.push_back(b);
    }
    if (h == g_win && (m == WM_CLOSE || (m == WM_SYSCOMMAND && (w & 0xFFF0) == SC_CLOSE))) return 0;
    return DefWindowProcW(h, m, w, l);
}

// ---- WM_INPUT: made-up HRAWINPUT values 0x1000.. answered by this exe's patched GetRawInputData import ----
using GetRawInputDataFn = UINT(WINAPI*)(HRAWINPUT, UINT, LPVOID, PUINT, UINT);
GetRawInputDataFn g_real_raw = nullptr;
std::vector<RAWINPUT> g_raw;
int g_raw_reads = 0;
constexpr uintptr_t kRawBase = 0x1000;
UINT WINAPI fake_raw(HRAWINPUT h, UINT cmd, LPVOID data, PUINT size, UINT header) {
    const uintptr_t i = reinterpret_cast<uintptr_t>(h) - kRawBase;
    if (i >= g_raw.size() || cmd != RID_INPUT || header != sizeof(RAWINPUTHEADER) || !size)
        return g_real_raw(h, cmd, data, size, header);
    ++g_raw_reads;
    const RAWINPUT& r = g_raw[i];
    if (!data) {
        *size = r.header.dwSize;
        return 0;
    }
    if (*size < r.header.dwSize) return static_cast<UINT>(-1);
    std::memcpy(data, &r, r.header.dwSize);
    return r.header.dwSize;
}
bool patch_import(const char* function, void* with, void** original) {
    auto* image = reinterpret_cast<unsigned char*>(GetModuleHandleW(nullptr));
    const auto* dos = reinterpret_cast<const IMAGE_DOS_HEADER*>(image);
    const auto* nt = reinterpret_cast<const IMAGE_NT_HEADERS64*>(image + dos->e_lfanew);
    const auto dir = nt->OptionalHeader.DataDirectory[IMAGE_DIRECTORY_ENTRY_IMPORT];
    for (auto* imp = reinterpret_cast<IMAGE_IMPORT_DESCRIPTOR*>(image + dir.VirtualAddress); imp->Name; ++imp) {
        auto* names = reinterpret_cast<IMAGE_THUNK_DATA64*>(image + (imp->OriginalFirstThunk ? imp->OriginalFirstThunk : imp->FirstThunk));
        auto* slots = reinterpret_cast<IMAGE_THUNK_DATA64*>(image + imp->FirstThunk);
        for (; names->u1.AddressOfData; ++names, ++slots) {
            if (IMAGE_SNAP_BY_ORDINAL64(names->u1.Ordinal)) continue;
            const auto* named = reinterpret_cast<const IMAGE_IMPORT_BY_NAME*>(image + names->u1.AddressOfData);
            if (std::strcmp(reinterpret_cast<const char*>(named->Name), function)) continue;
            DWORD old = 0;
            if (!VirtualProtect(&slots->u1.Function, sizeof(void*), PAGE_READWRITE, &old)) return false;
            *original = reinterpret_cast<void*>(slots->u1.Function);
            slots->u1.Function = reinterpret_cast<ULONGLONG>(with);
            VirtualProtect(&slots->u1.Function, sizeof(void*), old, &old);
            return true;
        }
    }
    return false;
}

LPARAM raw_key(USHORT make_code, USHORT flags, USHORT vkey) {
    RAWINPUT r{};
    r.header.dwType = RIM_TYPEKEYBOARD;
    r.header.dwSize = sizeof(RAWINPUTHEADER) + sizeof(RAWKEYBOARD);
    r.data.keyboard.MakeCode = make_code;
    r.data.keyboard.Flags = flags;
    r.data.keyboard.VKey = vkey;
    r.data.keyboard.Message = (flags & RI_KEY_BREAK) ? WM_KEYUP : WM_KEYDOWN;
    g_raw.push_back(r);
    return static_cast<LPARAM>(kRawBase + g_raw.size() - 1);
}
LPARAM raw_mouse(USHORT buttons, LONG dx = 0, LONG dy = 0, USHORT data = 0, USHORT flags = 0) {
    RAWINPUT r{};
    r.header.dwType = RIM_TYPEMOUSE;
    r.header.dwSize = sizeof(RAWINPUTHEADER) + sizeof(RAWMOUSE);
    r.data.mouse.usFlags = flags;
    r.data.mouse.usButtonFlags = buttons;
    r.data.mouse.usButtonData = data;
    r.data.mouse.lLastX = dx;
    r.data.mouse.lLastY = dy;
    g_raw.push_back(r);
    return static_cast<LPARAM>(kRawBase + g_raw.size() - 1);
}

// ---- subscribers ----
struct Got {
    std::vector<std::string> lines;
};
std::string text(const KilnUiWindowInput& r) {
    char b[160];
    switch (r.kind) {
        case KILN_UI_INPUT_RAW_KEY:
            std::snprintf(b, sizeof b, "raw %x %x %x", r.make_code, r.flags, r.vkey);
            break;
        case KILN_UI_INPUT_WINDOW_KEY:
            std::snprintf(b, sizeof b, "key %04x %llx %llx", r.message, static_cast<unsigned long long>(r.wparam),
                          static_cast<unsigned long long>(r.lparam));
            break;
        case KILN_UI_INPUT_MOUSE_BUTTON:
            std::snprintf(b, sizeof b, "button %u %u via %04x", r.button, r.down, r.message);
            break;
        case KILN_UI_INPUT_FOCUS_LOST:
            std::snprintf(b, sizeof b, "focus-lost %04x %llx", r.message, static_cast<unsigned long long>(r.wparam));
            break;
        default:
            std::snprintf(b, sizeof b, "kind %u", r.kind);
    }
    if (r.size != sizeof(KilnUiWindowInput)) std::snprintf(b + std::strlen(b), sizeof b - std::strlen(b), " size %u", r.size);
    return b;
}
void KILN_CALL collect(const KilnUiWindowInput* r, void* user) { static_cast<Got*>(user)->lines.push_back(text(*r)); }

std::string join(const std::vector<std::string>& v) {
    std::string s;
    for (const auto& x : v) s += "\n      " + x;
    return s.empty() ? " (none)" : s;
}

void send(UINT m, WPARAM w, LPARAM l) { SendMessageW(g_win, m, w, l); }

// lParam of a key message: repeat 1, scan code, extended, context (Alt), previous state, transition
LPARAM key_l(UINT scan, bool extended, bool up, bool alt = false) {
    return static_cast<LPARAM>(1u | (scan << 16) | (extended ? 1u << 24 : 0) | (alt ? 1u << 29 : 0) | (up ? 3u << 30 : 0));
}

// The sequence a player's input gives the window, and what a subscriber must get from it.
void play_everything() {
    send(WM_INPUT, RIM_INPUT, raw_key(0x43, RI_KEY_MAKE, VK_F9));
    send(WM_KEYDOWN, VK_F9, key_l(0x43, false, false));
    send(WM_CHAR, 'x', 1);                                             // no record
    send(WM_INPUT, RIM_INPUT, raw_key(0x43, RI_KEY_BREAK, VK_F9));
    send(WM_KEYUP, VK_F9, key_l(0x43, false, true));
    send(WM_SYSKEYDOWN, VK_MENU, key_l(0x38, false, false, true));
    send(WM_SYSKEYUP, VK_MENU, key_l(0x38, false, true, true));
    send(WM_INPUT, RIM_INPUT, raw_key(0x1d, RI_KEY_E0, VK_CONTROL));    // right Ctrl
    send(WM_INPUT, RIM_INPUT, raw_key(0x1d, RI_KEY_E0 | RI_KEY_BREAK, VK_CONTROL));
    send(WM_INPUT, RIM_INPUT, raw_key(0x1d, RI_KEY_E1, VK_PAUSE));      // Pause: the E1 record, then its key
    send(WM_INPUT, RIM_INPUT, raw_key(0x45, RI_KEY_MAKE, 0xff));
    send(WM_INPUT, RIM_INPUT, raw_key(0x1d, RI_KEY_E1 | RI_KEY_BREAK, VK_PAUSE));
    send(WM_INPUT, RIM_INPUT, raw_key(0x45, RI_KEY_BREAK, 0xff));
    send(WM_INPUT, RIM_INPUT, raw_key(0, RI_KEY_MAKE, VK_VOLUME_UP));   // a key without a make code: unchanged
    send(WM_INPUT, RIM_INPUT, raw_key(0, RI_KEY_BREAK, VK_VOLUME_UP));
    send(WM_INPUT, RIM_INPUT, raw_mouse(RI_MOUSE_BUTTON_4_DOWN));
    send(WM_INPUT, RIM_INPUT, raw_mouse(RI_MOUSE_RIGHT_BUTTON_UP | RI_MOUSE_LEFT_BUTTON_DOWN | RI_MOUSE_BUTTON_5_UP));
    send(WM_INPUT, RIM_INPUT, raw_mouse(RI_MOUSE_WHEEL, 0, 0, 120));     // no record
    send(WM_INPUT, RIM_INPUT, raw_mouse(0, 5, -3));                    // motion: no record
    send(WM_LBUTTONDOWN, MK_LBUTTON, MAKELPARAM(10, 20));
    send(WM_LBUTTONUP, 0, MAKELPARAM(10, 20));
    send(WM_LBUTTONDBLCLK, MK_LBUTTON, MAKELPARAM(10, 20));
    send(WM_RBUTTONDOWN, MK_RBUTTON, MAKELPARAM(1, 2));
    send(WM_RBUTTONUP, 0, MAKELPARAM(1, 2));
    send(WM_MBUTTONDOWN, MK_MBUTTON, 0);
    send(WM_MBUTTONUP, 0, 0);
    send(WM_XBUTTONDOWN, MAKEWPARAM(MK_XBUTTON1, XBUTTON1), 0);
    send(WM_XBUTTONUP, MAKEWPARAM(0, XBUTTON2), 0);
    send(WM_MOUSEMOVE, 0, MAKELPARAM(30, 40));                         // no record
    send(WM_MOUSEWHEEL, MAKEWPARAM(0, WHEEL_DELTA), 0);                // no record
    // One focus loss: both messages arrive, one record (the first message's).
    send(WM_ACTIVATEAPP, FALSE, 0);
    send(WM_KILLFOCUS, 0, 0);
    send(WM_KILLFOCUS, 0, 0);                                          // still the same loss
    send(WM_SETFOCUS, 0, 0);
    send(WM_KILLFOCUS, 0, 0);                                          // a new loss
    send(WM_ACTIVATEAPP, FALSE, 0);                                    // the same one
    send(WM_ACTIVATEAPP, TRUE, 0);
    send(WM_ACTIVATEAPP, FALSE, 0);                                    // a new loss
    send(WM_INPUT, RIM_INPUT, raw_key(0x1e, RI_KEY_MAKE, 'A'));         // a key while the window had lost the focus...
    send(WM_KILLFOCUS, 0, 0);                                          // ...so this loss clears it again
    send(WM_INPUT, RIM_INPUT, raw_key(0x1e, RI_KEY_BREAK, 'A'));
}
const std::vector<std::string> kEverything = {
    "raw 43 0 78",
    "key 0100 78 430001",
    "raw 43 1 78",
    "key 0101 78 c0430001",
    "key 0104 12 20380001",
    "key 0105 12 e0380001",
    "raw 1d 2 11",
    "raw 1d 3 11",
    "raw 1d 4 13",
    "raw 45 0 ff",
    "raw 1d 5 13",
    "raw 45 1 ff",
    "raw 0 0 af",
    "raw 0 1 af",
    "button 4 1 via 00ff",
    "button 1 1 via 00ff",
    "button 3 0 via 00ff",
    "button 5 0 via 00ff",
    "button 1 1 via 0201",
    "button 1 0 via 0202",
    "button 1 1 via 0203",
    "button 3 1 via 0204",
    "button 3 0 via 0205",
    "button 2 1 via 0207",
    "button 2 0 via 0208",
    "button 4 1 via 020b",
    "button 5 0 via 020c",
    "focus-lost 001c 0",
    "focus-lost 0008 0",
    "focus-lost 001c 0",
    "raw 1e 0 41",
    "focus-lost 0008 0",
    "raw 1e 1 41",
};

struct Run {
    std::vector<std::string> game, kiln, got;
    int raw_reads = 0;
};
template <class F>
Run run(F&& play, Got* got) {
    g_game.clear();
    kui::g_kiln_keys.clear();
    g_raw_reads = 0;
    if (got) got->lines.clear();
    play();
    return Run{g_game, kui::g_kiln_keys, got ? got->lines : std::vector<std::string>{}, g_raw_reads};
}

// The same input with and without a subscriber: the game and Kiln's own key handling see the same; the subscriber gets
// `want`.
void same_for_game(const char* what, void (*play)(), const std::vector<std::string>& want) {
    const Run before = run(play, nullptr);
    Got got;
    KilnHandle h = 0;
    check(kui::input_feed_subscribe(7, &collect, &got, &h) == KILN_OK && h, "%s: subscribed", what);
    const Run with = run(play, &got);
    check(with.got == want, "%s: the subscriber gets every record, unchanged and in order:%s\n    expected:%s", what,
          join(with.got).c_str(), join(want).c_str());
    check(with.game == before.game, "%s: the game's procedure gets the same %zu messages as without a subscriber:%s\n    without:%s",
          what, with.game.size(), join(with.game).c_str(), join(before.game).c_str());
    check(with.kiln == before.kiln, "%s: Kiln's own key handling gets the same %zu keys as without a subscriber", what, with.kiln.size());
    check(with.raw_reads == before.raw_reads, "%s: no extra GetRawInputData calls (%d, %d without)", what, with.raw_reads, before.raw_reads);
    check(kui::input_feed_unsubscribe(h) == KILN_OK, "%s: unsubscribed", what);
    const Run after = run(play, &got);
    check(after.got.empty() && after.game == before.game, "%s: after unsubscribe nothing is delivered (%zu records)", what, after.got.size());
}

bool contains(const std::vector<std::string>& v, const std::string& prefix) {
    for (const auto& x : v)
        if (x.rfind(prefix, 0) == 0) return true;
    return false;
}

void play_captured() {
    send(WM_INPUT, RIM_INPUT, raw_key(0x43, RI_KEY_MAKE, VK_F9));
    send(WM_KEYDOWN, VK_F9, key_l(0x43, false, false));
    send(WM_CHAR, 'x', 1);
    send(WM_INPUT, RIM_INPUT, raw_key(0x43, RI_KEY_BREAK, VK_F9));
    send(WM_KEYUP, VK_F9, key_l(0x43, false, true));
    send(WM_INPUT, RIM_INPUT, raw_mouse(RI_MOUSE_LEFT_BUTTON_DOWN));
    send(WM_LBUTTONDOWN, MK_LBUTTON, 0);
    send(WM_INPUT, RIM_INPUT, raw_mouse(RI_MOUSE_LEFT_BUTTON_UP));
    send(WM_LBUTTONUP, 0, 0);
}
const std::vector<std::string> kCaptured = {
    "raw 43 0 78", "key 0100 78 430001", "raw 43 1 78", "key 0101 78 c0430001",
    "button 1 1 via 00ff", "button 1 1 via 0201", "button 1 0 via 00ff", "button 1 0 via 0202",
};

void play_consumed() {  // Insert: the key a Kiln binding consumes here (the menu key's default)
    send(WM_INPUT, RIM_INPUT, raw_key(0x52, RI_KEY_E0, VK_INSERT));
    send(WM_KEYDOWN, VK_INSERT, key_l(0x52, true, false));
    send(WM_INPUT, RIM_INPUT, raw_key(0x52, RI_KEY_E0 | RI_KEY_BREAK, VK_INSERT));
    send(WM_KEYUP, VK_INSERT, key_l(0x52, true, true));
}
const std::vector<std::string> kConsumed = {"raw 52 2 2d", "key 0100 2d 1520001", "raw 52 3 2d", "key 0101 2d c1520001"};

void play_edge_keys() {
    send(WM_INPUT, RIM_INPUT, raw_key(0x2a, RI_KEY_E0, VK_SHIFT)); // Print Screen's fake extended Shift
    send(WM_INPUT, RIM_INPUT, raw_key(0x37, RI_KEY_E0, VK_SNAPSHOT));
    send(WM_INPUT, RIM_INPUT, raw_key(0x37, RI_KEY_E0 | RI_KEY_BREAK, VK_SNAPSHOT));
    send(WM_KEYUP, VK_SNAPSHOT, key_l(0x37, true, true));
    send(WM_INPUT, RIM_INPUT, raw_key(0x2a, RI_KEY_E0 | RI_KEY_BREAK, VK_SHIFT));
    send(WM_INPUT, RIM_INPUT, raw_key(0x38, RI_KEY_E0, VK_MENU)); // right Alt
    send(WM_INPUT, RIM_INPUT, raw_key(0x38, RI_KEY_E0 | RI_KEY_BREAK, VK_MENU));
    send(WM_INPUT, RIM_INPUT, raw_key(0x48, 0, VK_NUMPAD8));
    send(WM_INPUT, RIM_INPUT, raw_key(0x48, 0, VK_NUMPAD8)); // repeat is still a raw record
    send(WM_INPUT, RIM_INPUT, raw_key(0x48, RI_KEY_BREAK, VK_NUMPAD8));
    send(WM_INPUT, RIM_INPUT, raw_key(0x48, RI_KEY_E0, VK_UP)); // same make code, extended navigation key
    send(WM_INPUT, RIM_INPUT, raw_key(0x48, RI_KEY_E0 | RI_KEY_BREAK, VK_UP));
    send(WM_INPUT, RIM_INPUT, raw_mouse(RI_MOUSE_BUTTON_4_DOWN | RI_MOUSE_BUTTON_4_UP));
    send(WM_XBUTTONDBLCLK, MAKEWPARAM(MK_XBUTTON2, XBUTTON2), 0);
}
const std::vector<std::string> kEdgeKeys = {
    "raw 2a 2 10", "raw 37 2 2c", "raw 37 3 2c", "key 0101 2c c1370001", "raw 2a 3 10",
    "raw 38 2 12", "raw 38 3 12", "raw 48 0 68", "raw 48 0 68", "raw 48 1 68",
    "raw 48 2 26", "raw 48 3 26", "button 4 1 via 00ff", "button 4 0 via 00ff", "button 5 1 via 020d",
};

void raw_boundaries() {
    RAWINPUT hid{};
    hid.header.dwType = RIM_TYPEHID;
    hid.header.dwSize = 512; // only the size query succeeds; both readers' buffers are too small
    g_raw.push_back(hid);
    const LPARAM handle = static_cast<LPARAM>(kRawBase + g_raw.size() - 1);
    Got got;
    KilnHandle h = 0;
    kui::input_feed_subscribe(1, &collect, &got, &h);
    g_game.clear();
    g_raw_reads = 0;
    send(WM_INPUT, RIM_INPUT, handle);
    check(got.lines.empty() && g_game.size() == 1 && g_raw_reads == 2,
          "oversized HID record is not decoded, still reaches the game, and causes no oversized read");
    kui::input_feed_unsubscribe(h);

    const HWND other = CreateWindowExW(0, L"KilnWindowInputGame", L"other raw target", 0, 0, 0, 0, 0,
                                       HWND_MESSAGE, nullptr, GetModuleHandleW(nullptr), nullptr);
    const RAWINPUTDEVICE target{1, 6, 0, other};
    check(other && RegisterRawInputDevices(&target, 1, sizeof target), "raw keyboard targets another message-only window");
    check(kui::raw_input::registered_for(6, other) && !kui::raw_input::registered_for(6, g_win),
          "source selection distinguishes the raw target from a replacement window");
    DestroyWindow(other);
    check(!kui::raw_input::registered_for(6, g_win), "destroyed raw target does not disable the replacement's legacy input");
    const RAWINPUTDEVICE restore{1, 6, 0, nullptr};
    check(RegisterRawInputDevices(&restore, 1, sizeof restore), "raw keyboard registration restored");
}

// The keys physically down, as GetAsyncKeyState tells (this exe's import of it answers from here; without a display
// Wine's says no key is down).
bool g_physical[256] = {};
bool g_async_patched = false;
SHORT WINAPI fake_async_key_state(int vk) { return vk > 0 && vk < 256 && g_physical[vk] ? static_cast<SHORT>(0x8000) : 0; }

size_t new_presses(uint32_t vk) {
    char want[24];
    std::snprintf(want, sizeof want, "vk=%u ", vk);
    size_t n = 0;
    for (const auto& x : kui::g_kiln_keys)
        if (x.rfind(want, 0) == 0 && x.find("down=1 repeat=0") != std::string::npos) ++n;
    return n;
}

// Posted, then delivered by the message loop below, one at a time (pump_one) or all (pump): as input that waits in the
// queue while the window's thread is busy. The focus messages are sent: Windows delivers them ahead of the queued input.
void post(UINT m, WPARAM w, LPARAM l) { PostMessageW(g_win, m, w, l); }
bool pump_one() {
    MSG msg;
    if (!PeekMessageW(&msg, g_win, 0, 0, PM_REMOVE)) return false;
    DispatchMessageW(&msg);
    return true;
}
void pump() {
    while (pump_one()) {
    }
}
LPARAM repeat_l(UINT scan) { return key_l(scan, false, false) | (1ll << 30); }  // a down whose key was down before
// Kiln's last line for vk says this ("repeat=1"...).
bool last_of(uint32_t vk, const char* want) {
    char key[24];
    std::snprintf(key, sizeof key, "vk=%u ", vk);
    for (auto it = kui::g_kiln_keys.rbegin(); it != kui::g_kiln_keys.rend(); ++it)
        if (it->rfind(key, 0) == 0) return it->find(want) != std::string::npos;
    return false;
}
void raw_registered(bool on) {
    const RAWINPUTDEVICE d{1, 6, static_cast<DWORD>(on ? 0 : RIDEV_REMOVE), nullptr};
    check(RegisterRawInputDevices(&d, 1, sizeof d), on ? "raw keyboard registered again" : "raw keyboard unregistered");
}
// input.cpp's repeat window, from the same system setting (key_hold.h window_for_delay; key_hold_test checks it)
uint32_t g_window = 1500;
uint32_t window_for_delay(UINT setting) { return std::max<uint32_t>(1500, (std::min<UINT>(setting, 3) + 1) * 250 + 750); }

// One press counts once, whatever the focus does (GitHub #39, Nexus 179900169: one press of F8 opened Kiln Auto Loot's
// window and shut it 40 ms later). key_hold.h: a down is a repeat when no release came since the key's last down,
// handled within the repeat window; the focus's return only says which keys are still held.
void held_focus_lost() {
    UINT delay = 1;
    SystemParametersInfoW(SPI_GETKEYBOARDDELAY, 0, &delay, 0);
    g_window = window_for_delay(delay);
    check(g_async_patched, "this exe's GetAsyncKeyState import answers from the test (input_key_held at the focus's return)");
    kui::g_kiln_keys.clear();
    g_physical['J'] = true;
    send(WM_INPUT, RIM_INPUT, raw_key(0x24, RI_KEY_MAKE, 'J'));
    check(new_presses('J') == 1, "J goes down: a press");
    send(WM_KILLFOCUS, 0, 0);
    uint32_t mods = 0;
    check(kui::input_take_pressed(&mods) == 0, "focus loss discards a pending bind-capture press");
    g_physical['J'] = false;  // let go while the game had no focus: the release went to another window
    send(WM_SETFOCUS, 0, 0);
    check(!kui::input_key_held('J'), "a key let go while the game had no focus is not held once the focus is back");
    Sleep(g_window + 150);
    g_physical['J'] = true;
    post(WM_INPUT, RIM_INPUT, raw_key(0x24, RI_KEY_MAKE, 'J'));
    pump_one();
    check(new_presses('J') == 2 && last_of('J', "repeat=0"), "pressed again past the repeat window: a press (%zu)", new_presses('J'));

    // held all through a focus loss: its next down is a repeat
    send(WM_ACTIVATEAPP, FALSE, 0);
    check(kui::input_key_held('J'), "a key still down as the game loses the focus stays held");
    send(WM_ACTIVATEAPP, TRUE, 0);
    check(kui::input_key_held('J'), "and still held when the focus is back with it down");
    Sleep(30);
    post(WM_INPUT, RIM_INPUT, raw_key(0x24, RI_KEY_MAKE, 'J'));
    pump_one();
    check(new_presses('J') == 2 && last_of('J', "repeat=1"), "held through a focus loss: its next raw record is a repeat (%zu)",
          new_presses('J'));
    g_physical['J'] = false;
    post(WM_INPUT, RIM_INPUT, raw_key(0x24, RI_KEY_BREAK, 'J'));
    pump_one();
    check(!kui::input_key_held('J'), "its release ends it");

    // 18b: one press, its raw record, a focus loss, raw keyboard input gone for the window (key messages take over),
    // then the press's own key message 40 ms later: one press
    kui::g_kiln_keys.clear();
    g_physical[VK_F8] = true;
    send(WM_INPUT, RIM_INPUT, raw_key(0x42, RI_KEY_MAKE, VK_F8));
    check(new_presses(VK_F8) == 1, "F8's raw record: a press");
    Sleep(40);
    send(WM_KILLFOCUS, 0, 0);
    raw_registered(false);
    send(WM_KEYDOWN, VK_F8, key_l(0x42, false, false));  // the same press's message: the key was up before it
    check(new_presses(VK_F8) == 1 && last_of(VK_F8, "repeat=1"),
          "one press of F8, its raw record, a focus loss, then its key message 40 ms later: one press (%zu)%s",
          new_presses(VK_F8), join(kui::g_kiln_keys).c_str());
    send(WM_SETFOCUS, 0, 0);
    send(WM_KEYDOWN, VK_F8, repeat_l(0x42));
    check(new_presses(VK_F8) == 1, "and its repeat after the focus is back is no second press (%zu)", new_presses(VK_F8));
    g_physical[VK_F8] = false;
    send(WM_KEYUP, VK_F8, key_l(0x42, false, true));

    // key messages only: the previous-state bit marks a repeat, also of a key whose first down Kiln never saw
    kui::g_kiln_keys.clear();
    send(WM_KEYDOWN, 'L', repeat_l(0x26));
    check(new_presses('L') == 0, "a key message with the previous-state bit set is a repeat (%s)", join(kui::g_kiln_keys).c_str());
    send(WM_KEYUP, 'L', key_l(0x26, false, true));
    send(WM_KEYDOWN, 'L', key_l(0x26, false, false));
    check(new_presses('L') == 1, "after its release the next down is a press (%zu)", new_presses('L'));
    send(WM_KEYUP, 'L', key_l(0x26, false, true));
    raw_registered(true);
    std::memset(g_physical, 0, sizeof g_physical);
    send(WM_KILLFOCUS, 0, 0);
    send(WM_SETFOCUS, 0, 0);
}

// Input queued while the window's thread had not run yet, around the focus's return: neither a swallowed nor an invented
// press (the first review of dev29/uiinput: a GetAsyncKeyState snapshot at the return did both).
void queued_focus_return() {
    std::memset(g_physical, 0, sizeof g_physical);
    // A: F7 pressed after the focus came back, before the window's thread got to it: the press counts
    kui::g_kiln_keys.clear();
    send(WM_KILLFOCUS, 0, 0);
    post(WM_INPUT, RIM_INPUT, raw_key(0x41, RI_KEY_MAKE, VK_F7));
    post(WM_KEYDOWN, VK_F7, key_l(0x41, false, false));
    g_physical[VK_F7] = true;
    Sleep(30);
    send(WM_SETFOCUS, 0, 0);
    pump_one();
    check(new_presses(VK_F7) == 1, "A: a raw press queued before the focus's return was handled counts (%zu)%s",
          new_presses(VK_F7), join(kui::g_kiln_keys).c_str());
    pump_one();
    check(new_presses(VK_F7) == 1, "A: its key message is no second press (%zu)", new_presses(VK_F7));
    Sleep(30);
    post(WM_INPUT, RIM_INPUT, raw_key(0x41, RI_KEY_MAKE, VK_F7));
    post(WM_KEYDOWN, VK_F7, repeat_l(0x41));
    pump_one();
    check(new_presses(VK_F7) == 1 && last_of(VK_F7, "repeat=1"), "A: its repeat after that is a repeat (%zu)", new_presses(VK_F7));
    pump();
    g_physical[VK_F7] = false;
    post(WM_INPUT, RIM_INPUT, raw_key(0x41, RI_KEY_BREAK, VK_F7));
    post(WM_KEYUP, VK_F7, key_l(0x41, false, true));
    pump();
    check(!kui::input_key_held(VK_F7), "A: released, not held");

    // A with key messages only (no raw keyboard input)
    raw_registered(false);
    kui::g_kiln_keys.clear();
    send(WM_KILLFOCUS, 0, 0);
    post(WM_KEYDOWN, VK_F6, key_l(0x40, false, false));
    g_physical[VK_F6] = true;
    Sleep(30);
    send(WM_SETFOCUS, 0, 0);
    pump_one();
    check(new_presses(VK_F6) == 1, "A, key messages only: a press queued before the focus's return was handled counts (%zu)%s",
          new_presses(VK_F6), join(kui::g_kiln_keys).c_str());
    g_physical[VK_F6] = false;
    post(WM_KEYUP, VK_F6, key_l(0x40, false, true));
    pump();
    check(!kui::input_key_held(VK_F6), "A, key messages only: released, not held");
    raw_registered(true);

    // B: J held through the focus's return; its repeat and its release queued before the return was handled (which sees
    // J up): the old repeat is no new press, then its release, then a new press counts
    kui::g_kiln_keys.clear();
    g_physical['J'] = true;
    post(WM_INPUT, RIM_INPUT, raw_key(0x24, RI_KEY_MAKE, 'J'));
    post(WM_KEYDOWN, 'J', key_l(0x24, false, false));
    pump();
    check(new_presses('J') == 1, "B: J goes down: a press");
    send(WM_KILLFOCUS, 0, 0);
    post(WM_INPUT, RIM_INPUT, raw_key(0x24, RI_KEY_MAKE, 'J'));
    post(WM_KEYDOWN, 'J', repeat_l(0x24));
    post(WM_INPUT, RIM_INPUT, raw_key(0x24, RI_KEY_BREAK, 'J'));
    post(WM_KEYUP, 'J', key_l(0x24, false, true));
    g_physical['J'] = false;
    Sleep(30);
    send(WM_SETFOCUS, 0, 0);
    pump_one();
    check(new_presses('J') == 1 && last_of('J', "repeat=1"), "B: the queued older raw repeat is a repeat (%zu)%s", new_presses('J'),
          join(kui::g_kiln_keys).c_str());
    pump_one();
    check(new_presses('J') == 1, "B: its key message too (%zu)", new_presses('J'));
    pump_one();
    check(!kui::input_key_held('J'), "B: the queued release ends the hold");
    pump();
    Sleep(30);
    g_physical['J'] = true;
    post(WM_INPUT, RIM_INPUT, raw_key(0x24, RI_KEY_MAKE, 'J'));
    pump_one();
    check(new_presses('J') == 2 && last_of('J', "repeat=0"), "B: the next press after that counts (%zu)", new_presses('J'));
    g_physical['J'] = false;
    post(WM_INPUT, RIM_INPUT, raw_key(0x24, RI_KEY_BREAK, 'J'));
    pump();
    std::memset(g_physical, 0, sizeof g_physical);
    send(WM_KILLFOCUS, 0, 0);
    send(WM_SETFOCUS, 0, 0);
}

// The second review of dev29/uiinput: message times at the same tick as the return and stale ones of sent messages, a
// raw repeat handled ahead of the press's first key message, a raw record whose key message never came; plus fast taps,
// a long hold and the rule's two known misses (printed as NOTE, not checked).
void press_rule_cases() {
    std::memset(g_physical, 0, sizeof g_physical);
    // 1a: a press in the same tick as the focus's return, then its repeat: one press
    kui::g_kiln_keys.clear();
    send(WM_KILLFOCUS, 0, 0);
    send(WM_SETFOCUS, 0, 0);
    g_physical['K'] = true;
    post(WM_INPUT, RIM_INPUT, raw_key(0x25, RI_KEY_MAKE, 'K'));  // posted at once: the return's tick
    pump_one();
    check(new_presses('K') == 1, "a press at the focus's return's tick: a press (%zu)", new_presses('K'));
    Sleep(30);
    post(WM_INPUT, RIM_INPUT, raw_key(0x25, RI_KEY_MAKE, 'K'));
    pump_one();
    check(new_presses('K') == 1 && last_of('K', "repeat=1"), "its repeat 30 ms later is a repeat (%zu)", new_presses('K'));
    send(WM_INPUT, RIM_INPUT, raw_key(0x25, RI_KEY_MAKE, 'K'));  // sent: the message time is the last queued one's
    check(new_presses('K') == 1 && last_of('K', "repeat=1"), "a sent repeat (a stale message time) is a repeat (%zu)", new_presses('K'));
    // 1b: the focus back with K down, then K's release: not held, and a later focus loss does not make it held again
    send(WM_KILLFOCUS, 0, 0);
    send(WM_SETFOCUS, 0, 0);
    check(kui::input_key_held('K'), "the focus back with K down: K held");
    g_physical['K'] = false;
    send(WM_INPUT, RIM_INPUT, raw_key(0x25, RI_KEY_BREAK, 'K'));
    check(!kui::input_key_held('K'), "K's release: not held");
    send(WM_KILLFOCUS, 0, 0);
    check(!kui::input_key_held('K'), "a focus loss after it: still not held");
    send(WM_SETFOCUS, 0, 0);
    check(!kui::input_key_held('K'), "and the focus back: still not held");
    g_physical['K'] = true;
    send(WM_INPUT, RIM_INPUT, raw_key(0x25, RI_KEY_MAKE, 'K'));
    check(new_presses('K') == 2, "K's next down after its release: a press (%zu)", new_presses('K'));
    g_physical['K'] = false;
    send(WM_INPUT, RIM_INPUT, raw_key(0x25, RI_KEY_BREAK, 'K'));

    // 2: a raw repeat handled ahead of the press's first key message, raw keyboard input gone before that message
    kui::g_kiln_keys.clear();
    post(WM_INPUT, RIM_INPUT, raw_key(0x32, RI_KEY_MAKE, 'M'));
    post(WM_INPUT, RIM_INPUT, raw_key(0x32, RI_KEY_MAKE, 'M'));
    post(WM_KEYDOWN, 'M', key_l(0x32, false, false));
    post(WM_KEYDOWN, 'M', repeat_l(0x32));
    pump_one();
    check(new_presses('M') == 1, "M's raw record: a press (%zu)", new_presses('M'));
    pump_one();
    check(new_presses('M') == 1 && last_of('M', "repeat=1"), "M's raw repeat queued ahead of the key messages: a repeat (%zu)",
          new_presses('M'));
    raw_registered(false);
    pump_one();
    check(new_presses('M') == 1 && last_of('M', "repeat=1"),
          "the press's first key message after it (previous state up, key messages now): no second press (%zu)%s",
          new_presses('M'), join(kui::g_kiln_keys).c_str());
    pump_one();
    check(new_presses('M') == 1, "the repeat's key message: no press either (%zu)", new_presses('M'));
    send(WM_KEYUP, 'M', key_l(0x32, false, true));
    raw_registered(true);
    // the same with the review's times: raw down, a raw repeat 250 ms later, then the first key message
    kui::g_kiln_keys.clear();
    send(WM_INPUT, RIM_INPUT, raw_key(0x32, RI_KEY_MAKE, 'M'));
    Sleep(250);
    send(WM_INPUT, RIM_INPUT, raw_key(0x32, RI_KEY_MAKE, 'M'));
    raw_registered(false);
    send(WM_KEYDOWN, 'M', key_l(0x32, false, false));
    check(new_presses('M') == 1, "raw down, raw repeat 250 ms later, then the first key message: one press (%zu)%s",
          new_presses('M'), join(kui::g_kiln_keys).c_str());
    send(WM_KEYUP, 'M', key_l(0x32, false, true));
    raw_registered(true);

    // 3: a raw record whose key message never came, a focus loss, the release elsewhere, the focus back with raw
    // keyboard input gone, then a new key message past the repeat window: a press
    kui::g_kiln_keys.clear();
    g_physical['O'] = true;
    send(WM_INPUT, RIM_INPUT, raw_key(0x18, RI_KEY_MAKE, 'O'));
    check(new_presses('O') == 1, "O's raw record (no key message follows): a press");
    send(WM_KILLFOCUS, 0, 0);
    g_physical['O'] = false;
    send(WM_SETFOCUS, 0, 0);
    check(!kui::input_key_held('O'), "O let go while away: not held once the focus is back");
    raw_registered(false);
    Sleep(g_window + 150);
    g_physical['O'] = true;
    send(WM_KEYDOWN, 'O', key_l(0x18, false, false));
    check(new_presses('O') == 2, "a new key message for O past the repeat window: a press (%zu)%s", new_presses('O'),
          join(kui::g_kiln_keys).c_str());
    g_physical['O'] = false;
    send(WM_KEYUP, 'O', key_l(0x18, false, true));
    check(!kui::input_key_held('O'), "its release: not held");
    // the known miss: the same, 100 ms after the raw record
    kui::g_kiln_keys.clear();
    send(WM_KEYDOWN, 'P', key_l(0x19, false, false));
    send(WM_KILLFOCUS, 0, 0);
    send(WM_SETFOCUS, 0, 0);
    Sleep(100);
    send(WM_KEYDOWN, 'P', key_l(0x19, false, false));
    std::printf("NOTE known miss: a key let go while away (release not seen) and pressed again 100 ms later counts %s\n",
                new_presses('P') == 2 ? "a press" : "a repeat");
    send(WM_KEYUP, 'P', key_l(0x19, false, true));
    raw_registered(true);

    // fast taps with their releases seen: two presses
    kui::g_kiln_keys.clear();
    send(WM_INPUT, RIM_INPUT, raw_key(0x10, RI_KEY_MAKE, 'Q'));
    send(WM_INPUT, RIM_INPUT, raw_key(0x10, RI_KEY_BREAK, 'Q'));
    check(new_presses('Q') == 1 && !kui::input_key_held('Q'), "a tap of Q: one press, released (%zu)", new_presses('Q'));
    Sleep(40);
    send(WM_INPUT, RIM_INPUT, raw_key(0x10, RI_KEY_MAKE, 'Q'));
    check(new_presses('Q') == 2, "a second tap 40 ms later: a second press (%zu)", new_presses('Q'));
    send(WM_INPUT, RIM_INPUT, raw_key(0x10, RI_KEY_BREAK, 'Q'));

    // a long hold: the first repeat after a 600 ms repeat delay, then fast repeats: one press
    kui::g_kiln_keys.clear();
    send(WM_INPUT, RIM_INPUT, raw_key(0x13, RI_KEY_MAKE, 'R'));
    Sleep(600);
    send(WM_INPUT, RIM_INPUT, raw_key(0x13, RI_KEY_MAKE, 'R'));
    check(new_presses('R') == 1 && last_of('R', "repeat=1"), "a hold: the first repeat 600 ms later is a repeat (%zu)", new_presses('R'));
    Sleep(40);
    send(WM_INPUT, RIM_INPUT, raw_key(0x13, RI_KEY_MAKE, 'R'));
    check(new_presses('R') == 1, "and the next 40 ms later (%zu)", new_presses('R'));
    send(WM_INPUT, RIM_INPUT, raw_key(0x13, RI_KEY_BREAK, 'R'));
    check(!kui::input_key_held('R'), "released, not held");

    // the other known miss: a key held through a focus loss longer than the repeat window
    kui::g_kiln_keys.clear();
    g_physical['T'] = true;
    send(WM_INPUT, RIM_INPUT, raw_key(0x14, RI_KEY_MAKE, 'T'));
    send(WM_KILLFOCUS, 0, 0);
    Sleep(g_window + 150);
    send(WM_SETFOCUS, 0, 0);
    post(WM_INPUT, RIM_INPUT, raw_key(0x14, RI_KEY_MAKE, 'T'));
    pump_one();
    std::printf("NOTE known miss: a key held through a focus loss longer than the %u ms window: its next repeat counts %s\n",
                g_window, new_presses('T') == 2 ? "a press" : "a repeat");
    g_physical['T'] = false;
    send(WM_INPUT, RIM_INPUT, raw_key(0x14, RI_KEY_BREAK, 'T'));
    std::memset(g_physical, 0, sizeof g_physical);
    send(WM_KILLFOCUS, 0, 0);
    send(WM_SETFOCUS, 0, 0);
}

void raw_unregistered() {
    kui::g_consume_vk = 'J';
    const RAWINPUTDEVICE remove{1, 6, RIDEV_REMOVE, nullptr};
    check(RegisterRawInputDevices(&remove, 1, sizeof remove), "raw keyboard unregistered");
    kui::g_kiln_keys.clear();
    g_game.clear();
    send(WM_KEYDOWN, 'J', key_l(0x24, false, false));
    check(kui::input_key_held('J') && !contains(g_game, "0100 "),
          "legacy key after raw stops reaches Kiln's binding and is consumed");
    send(WM_KEYUP, 'J', key_l(0x24, false, true));
    check(!kui::input_key_held('J') && kui::g_kiln_keys.size() == 2,
          "legacy release after raw stops clears Kiln's held key (%zu callbacks)", kui::g_kiln_keys.size());
    const RAWINPUTDEVICE add{1, 6, 0, nullptr};
    check(RegisterRawInputDevices(&add, 1, sizeof add), "raw keyboard registered again");
    kui::g_consume_vk = 0;
}

// ---- lifetime ----
struct Blocking {
    HANDLE inside, release;
    std::atomic<int> calls{0};
};
void KILN_CALL blocking(const KilnUiWindowInput*, void* user) {
    auto* b = static_cast<Blocking*>(user);
    if (b->calls.fetch_add(1) == 0) {
        SetEvent(b->inside);
        WaitForSingleObject(b->release, 10000);
    }
}
struct Self {
    KilnHandle handle = 0;
    int calls = 0;
    KilnResult result = -1;
};
void KILN_CALL self_unsubscribe(const KilnUiWindowInput*, void* user) {
    auto* s = static_cast<Self*>(user);
    ++s->calls;
    s->result = kui::input_feed_unsubscribe(s->handle);
}
void KILN_CALL faulting(const KilnUiWindowInput*, void* user) {
    ++*static_cast<int*>(user);
    RaiseException(0xC0000005, 0, 0, nullptr);
}

struct Nested {
    KilnHandle outer_handle = 0, inner_handle = 0;
    bool inside = false, finished = false;
    int calls = 0;
    KilnResult result = -1;
};
void KILN_CALL outer_callback(const KilnUiWindowInput*, void* user) {
    auto* n = static_cast<Nested*>(user);
    ++n->calls;
    if (n->inside || n->finished) return;
    n->inside = true;
    send(WM_KEYDOWN, 'N', key_l(0x31, false, false));
    n->inside = false;
    n->finished = true;
}
void KILN_CALL inner_callback(const KilnUiWindowInput*, void* user) {
    auto* n = static_cast<Nested*>(user);
    if (n->inside && n->result == -1) n->result = kui::input_feed_unsubscribe(n->outer_handle);
}
void nested_unsubscribe() {
    Nested n;
    kui::input_feed_subscribe(1, &outer_callback, &n, &n.outer_handle);
    kui::input_feed_subscribe(2, &inner_callback, &n, &n.inner_handle);
    send(WM_KEYDOWN, 'M', key_l(0x32, false, false));
    check(n.finished && n.result == KILN_ERR_WRONG_THREAD,
          "a nested callback cannot drain an outer callback still on this thread's stack (result %d)", n.result);
    check(kui::input_feed_unsubscribe(n.outer_handle) == KILN_OK,
          "the canceled outer callback can be drained after it returns");
    send(WM_KEYUP, 'M', key_l(0x32, false, true));
    check(n.calls == 2, "the canceled outer callback gets no more records (%d calls)", n.calls);
    kui::input_feed_unsubscribe(n.inner_handle);
}

void KILN_CALL recursive_self(const KilnUiWindowInput*, void* user) {
    auto* n = static_cast<Nested*>(user);
    if (!n->inside) {
        n->inside = true;
        send(WM_KEYDOWN, 'P', key_l(0x19, false, false));
        n->inside = false;
    } else {
        n->result = kui::input_feed_unsubscribe(n->outer_handle);
    }
}
void recursive_unsubscribe() {
    Nested n;
    kui::input_feed_subscribe(1, &recursive_self, &n, &n.outer_handle);
    send(WM_KEYDOWN, 'O', key_l(0x18, false, false));
    check(n.result == KILN_ERR_WRONG_THREAD,
          "self-unsubscribe cannot drain an earlier invocation of the same callback (result %d)", n.result);
    check(kui::input_feed_unsubscribe(n.outer_handle) == KILN_OK, "recursive self-unsubscribe can be retried after return");
}

struct Mutation {
    KilnHandle victim = 0, added = 0;
    Got got;
    int calls = 0;
    KilnResult canceled = -1;
};
void KILN_CALL mutate(const KilnUiWindowInput*, void* user) {
    auto* m = static_cast<Mutation*>(user);
    if (m->calls++ != 0) return;
    kui::input_feed_subscribe(3, &collect, &m->got, &m->added);
    m->canceled = kui::input_feed_unsubscribe(m->victim);
}
void delivery_mutation() {
    Mutation m;
    Got victim;
    KilnHandle first = 0;
    kui::input_feed_subscribe(1, &mutate, &m, &first);
    kui::input_feed_subscribe(2, &collect, &victim, &m.victim);
    send(WM_KEYDOWN, 'Q', key_l(0x10, false, false));
    check(m.canceled == KILN_OK && victim.lines.empty(), "a callback cancels another queued callback without waiting");
    check(m.added && m.got.lines.empty(), "a subscriber added during delivery does not receive that record");
    send(WM_KEYUP, 'Q', key_l(0x10, false, true));
    check(m.got.lines.size() == 1 && victim.lines.empty(), "the new subscriber receives the next record, not the canceled one");
    kui::input_feed_unsubscribe(first);
    kui::input_feed_unsubscribe(m.added);

    Blocking b;
    b.inside = CreateEventW(nullptr, TRUE, FALSE, nullptr);
    b.release = CreateEventW(nullptr, TRUE, FALSE, nullptr);
    KilnHandle blocked = 0;
    kui::input_feed_subscribe(1, &blocking, &b, &blocked);
    KilnResult result = -1;
    std::thread other([&] {
        if (WaitForSingleObject(b.inside, 10000) == WAIT_OBJECT_0) {
            kui::CallbackLifetime caller;
            kui::CallbackLifetime::Invocation invocation(&caller);
            kui::t_callback = &caller;
            result = kui::input_feed_unsubscribe(blocked);
            kui::t_callback = nullptr;
        }
        SetEvent(b.release);
    });
    send(WM_KEYDOWN, 'R', key_l(0x13, false, false));
    other.join();
    check(result == KILN_ERR_WRONG_THREAD, "another thread's callback cancels without waiting for an active callback (%d)", result);
    check(kui::input_feed_unsubscribe(blocked) == KILN_OK, "a canceled cross-thread callback drains on retry outside callbacks");
    CloseHandle(b.inside);
    CloseHandle(b.release);
}

void lifetime() {
    // A call in flight on the window thread: unsubscribe from another thread waits for it, and nothing comes after.
    Blocking b;
    b.inside = CreateEventW(nullptr, TRUE, FALSE, nullptr);
    b.release = CreateEventW(nullptr, TRUE, FALSE, nullptr);
    KilnHandle h = 0;
    kui::input_feed_subscribe(1, &blocking, &b, &h);
    std::atomic<bool> returned{false};
    KilnResult result = -1;
    bool waited = false;
    std::thread other([&] {
        if (WaitForSingleObject(b.inside, 10000) != WAIT_OBJECT_0) return;
        std::thread unsub([&] {
            result = kui::input_feed_unsubscribe(h);
            returned = true;
        });
        Sleep(300);
        waited = !returned.load();
        SetEvent(b.release);
        unsub.join();
    });
    send(WM_INPUT, RIM_INPUT, raw_key(0x43, RI_KEY_MAKE, VK_F9));  // the window thread: blocks inside the callback
    other.join();
    check(waited, "unsubscribe from another thread waits while the callback runs on the window thread");
    check(returned && result == KILN_OK, "...and returns KILN_OK once it ended (%d)", result);
    const int calls = b.calls.load();
    send(WM_INPUT, RIM_INPUT, raw_key(0x43, RI_KEY_BREAK, VK_F9));
    send(WM_KEYUP, VK_F9, key_l(0x43, false, true));
    send(WM_KILLFOCUS, 0, 0);
    check(calls == 1 && b.calls.load() == 1, "no call after unsubscribe returned (%d calls)", b.calls.load());
    check(kui::input_feed_unsubscribe(h) == KILN_ERR_NOT_FOUND, "a second unsubscribe: not found");

    // From inside its own callback.
    Self s;
    kui::input_feed_subscribe(1, &self_unsubscribe, &s, &s.handle);
    send(WM_KEYDOWN, 'B', key_l(0x30, false, false));
    send(WM_KEYUP, 'B', key_l(0x30, false, true));
    check(s.calls == 1 && s.result == KILN_OK, "a callback can unsubscribe itself (%d calls, result %d)", s.calls, s.result);

    // A faulting subscriber is removed; the others go on.
    int faults = 0;
    Got got;
    KilnHandle hf = 0, hg = 0;
    kui::input_feed_subscribe(1, &faulting, &faults, &hf);
    kui::input_feed_subscribe(2, &collect, &got, &hg);
    const int errors = kui::g_errors;
    send(WM_KEYDOWN, 'C', key_l(0x2e, false, false));
    send(WM_KEYUP, 'C', key_l(0x2e, false, true));
    check(faults == 1 && kui::g_errors == errors + 1, "a faulting callback runs once and is removed, with an error line (%d)", faults);
    check(got.lines.size() == 2, "the other subscriber still gets both records (%zu)", got.lines.size());
    check(kui::input_feed_unsubscribe(hf) == KILN_ERR_NOT_FOUND, "the faulting one is gone");
    // Two subscribers get the same records.
    Got second;
    KilnHandle h2 = 0;
    kui::input_feed_subscribe(3, &collect, &second, &h2);
    got.lines.clear();
    send(WM_INPUT, RIM_INPUT, raw_key(0x2e, RI_KEY_MAKE, 'C'));
    check(got.lines == second.lines && got.lines.size() == 1, "two subscribers get the same records");
    // A new subscription starts with the focus as "not lost": its first loss gives a record.
    send(WM_KILLFOCUS, 0, 0);
    const auto old_loss = got.lines;
    Got late;
    KilnHandle hl = 0;
    kui::input_feed_subscribe(5, &collect, &late, &hl);
    send(WM_ACTIVATEAPP, FALSE, 0);  // the second notification of the same loss, with a new subscriber in between
    check(got.lines == old_loss, "adding a subscriber does not deliver the same focus loss twice to existing subscribers");
    check(late.lines == std::vector<std::string>{"focus-lost 001c 0"}, "the late subscriber gets its first loss notification");
    kui::input_feed_unsubscribe(hl);
    kui::input_feed_unsubscribe(hg);
    kui::input_feed_unsubscribe(h2);
    Got fresh;
    KilnHandle h3 = 0;
    kui::input_feed_subscribe(4, &collect, &fresh, &h3);
    send(WM_KILLFOCUS, 0, 0);
    check(fresh.lines == std::vector<std::string>{"focus-lost 0008 0"}, "a new subscriber gets its first focus loss:%s", join(fresh.lines).c_str());
    kui::input_feed_unsubscribe(h3);
    check(kui::input_feed_subscribe(1, nullptr, nullptr, &h3) == KILN_ERR_INVALID_ARGUMENT, "no fn: INVALID_ARGUMENT");
}

// ---- the middle and side buttons and the wheel as key presses (mouse_press.h) ----
size_t count_prefix(const std::vector<std::string>& v, const std::string& prefix) {
    size_t n = 0;
    for (const auto& x : v) n += x.rfind(prefix, 0) == 0;
    return n;
}
size_t count_if_has(const std::vector<std::string>& v, const std::string& part) {
    size_t n = 0;
    for (const auto& x : v) n += x.find(part) != std::string::npos;
    return n;
}
// Posted, then taken from the queue and dispatched as a game's message loop does: the message carries its own message
// time (GetMessageTime), unlike a sent one, which carries the time of the last message taken.
void post_pump(UINT m, WPARAM w, LPARAM l) {
    PostMessageW(g_win, m, w, l);
    MSG msg;
    while (PeekMessageW(&msg, g_win, 0, 0, PM_REMOVE)) DispatchMessageW(&msg);
}
// Kiln's key lines for one vk and transition ("vk=256 ... down=1"), presses only: a part of a wheel notch is asked as a
// repeat (would a subscriber keep the notch?), which `parts` counts.
size_t presses(const Run& r, uint32_t vk, bool down = true, bool repeat = false) {
    size_t n = 0;
    char want[32];
    std::snprintf(want, sizeof want, "down=%u repeat=%u", down ? 1u : 0u, repeat ? 1u : 0u);
    for (const auto& x : r.kiln) {
        unsigned v = 0;
        if (std::sscanf(x.c_str(), "vk=%u", &v) == 1 && v == vk && x.find(want) != std::string::npos) ++n;
    }
    return n;
}
size_t parts(const Run& r, uint32_t vk) { return presses(r, vk, true, true); }
size_t all_presses(const Run& r) { return r.kiln.size() - count_if_has(r.kiln, "repeat=1"); }
// The modifiers the window thread reads (GetKeyState): Ctrl and Shift held or not.
void hold(bool ctrl, bool shift = false) {
    BYTE ks[256] = {};
    GetKeyboardState(ks);
    ks[VK_CONTROL] = ks[VK_LCONTROL] = ctrl ? 0x80 : 0;
    ks[VK_SHIFT] = ks[VK_LSHIFT] = shift ? 0x80 : 0;
    SetKeyboardState(ks);
}
// The window forgets pending twins and notches with the focus (as after alt-tab): each case starts clean.
void fresh() {
    send(WM_KILLFOCUS, 0, 0);
    send(WM_SETFOCUS, 0, 0);
}
WPARAM wheel_w(int delta) { return MAKEWPARAM(0, static_cast<WORD>(static_cast<SHORT>(delta))); }
void raw_wheel(int delta, USHORT more = 0, LONG dx = 0, LONG dy = 0) {
    send(WM_INPUT, RIM_INPUT, raw_mouse(RI_MOUSE_WHEEL | more, dx, dy, static_cast<USHORT>(static_cast<SHORT>(delta))));
}
void msg_wheel(int delta) { send(WM_MOUSEWHEEL, wheel_w(delta), MAKELPARAM(10, 10)); }
std::string game_text(const Run& r) { return join(r.game); }
bool game_has_raw_wheel(const Run& r) {
    for (const auto& x : r.game) {
        unsigned flags = 0;
        if (std::sscanf(x.c_str(), "00ff mouse %x", &flags) == 1 && (flags & (RI_MOUSE_WHEEL | RI_MOUSE_HWHEEL))) return true;
    }
    return false;
}

void mouse_wheel_presses() {
    fresh();
    Run r = run([] { raw_wheel(120); msg_wheel(120); }, nullptr);
    check(presses(r, KILN_UI_VK_WHEEL_UP) == 1 && r.kiln.size() == 1,
          "wheel: a raw record and the WM_MOUSEWHEEL of the same notch give ONE press (WheelUp):%s", join(r.kiln).c_str());
    check(r.kiln.size() == 1 && r.kiln[0].find("mods=0 down=1 repeat=0 captured=0") != std::string::npos,
          "wheel: the notch is a press without modifiers, no repeat, not captured: %s", r.kiln.empty() ? "" : r.kiln[0].c_str());
    check(game_has_raw_wheel(r) && contains(r.game, "020a "), "wheel: no key subscriber took it: the game got both:%s",
          game_text(r).c_str());
    r = run([] { msg_wheel(-120); raw_wheel(-120); }, nullptr);
    check(presses(r, KILN_UI_VK_WHEEL_DOWN) == 1 && r.kiln.size() == 1,
          "wheel: the message before its raw record also gives ONE press (WheelDown):%s", join(r.kiln).c_str());
    r = run([] { raw_wheel(120); raw_wheel(120); msg_wheel(120); msg_wheel(120); }, nullptr);
    check(presses(r, KILN_UI_VK_WHEEL_UP) == 2 && r.kiln.size() == 2,
          "wheel: two raw records drained ahead of their two messages give two presses:%s", join(r.kiln).c_str());
    fresh();
    r = run([] { raw_wheel(120); raw_wheel(120); raw_wheel(120); }, nullptr);
    check(presses(r, KILN_UI_VK_WHEEL_UP) == 3, "wheel: raw records without messages: a press each (%zu)", presses(r, KILN_UI_VK_WHEEL_UP));
    fresh();
    r = run([] { msg_wheel(120); msg_wheel(120); }, nullptr);
    check(presses(r, KILN_UI_VK_WHEEL_UP) == 2, "wheel: messages without raw records: a press each (%zu)", presses(r, KILN_UI_VK_WHEEL_UP));
    fresh();
    r = run([] {
        send(WM_INPUT, RIM_INPUT, raw_mouse(RI_MOUSE_HWHEEL, 0, 0, 120));
        send(WM_MOUSEHWHEEL, wheel_w(120), 0);
        send(WM_MOUSEHWHEEL, wheel_w(-120), 0);
        send(WM_INPUT, RIM_INPUT, raw_mouse(RI_MOUSE_HWHEEL, 0, 0, static_cast<USHORT>(-120)));
    }, nullptr);
    check(presses(r, KILN_UI_VK_WHEEL_RIGHT) == 1 && presses(r, KILN_UI_VK_WHEEL_LEFT) == 1 && r.kiln.size() == 2,
          "wheel: the horizontal wheel the same way (WheelRight, WheelLeft once each):%s", join(r.kiln).c_str());
    fresh();
    r = run([] { raw_wheel(240); msg_wheel(240); }, nullptr);
    check(presses(r, KILN_UI_VK_WHEEL_UP) == 2, "wheel: a turn of two notches in one record gives two presses (%zu)",
          presses(r, KILN_UI_VK_WHEEL_UP));
    // Wine merges a queued WM_MOUSEWHEEL with the next one at the same cursor position, across the WM_INPUT records
    // between them (server/queue.c merge_mousewheel): two turns come as two records, then one +240 message. Posted
    // messages are not merged, so the harness delivers what Wine delivers after the merge.
    fresh();
    r = run([] { raw_wheel(120); raw_wheel(120); msg_wheel(240); }, nullptr);
    check(presses(r, KILN_UI_VK_WHEEL_UP) == 2 && all_presses(r) == 2,
          "wheel: two records and one merged +240 message give two presses, not four:%s", join(r.kiln).c_str());
    r = run([] { raw_wheel(-240); msg_wheel(-120); msg_wheel(-120); }, nullptr);
    check(presses(r, KILN_UI_VK_WHEEL_DOWN) == 2 && all_presses(r) == 2,
          "wheel: one -240 record and two -120 messages give two presses:%s", join(r.kiln).c_str());
    // A record and its message one Windows tick apart in message time (posted, so the message carries its own time)
    fresh();
    r = run([] {
        post_pump(WM_NULL, 0, 0);
        raw_wheel(120);  // carries the WM_NULL's time
        Sleep(20);
        post_pump(WM_MOUSEWHEEL, wheel_w(120), 0);
    }, nullptr);
    check(presses(r, KILN_UI_VK_WHEEL_UP) == 1, "wheel: a record and its message 20 ms apart in message time give ONE press (%zu)",
          presses(r, KILN_UI_VK_WHEEL_UP));
}

void mouse_wheel_small_deltas() {
    fresh();
    Run r = run([] {
        for (int i = 0; i < 3; ++i) { raw_wheel(30); msg_wheel(30); }
    }, nullptr);
    check(all_presses(r) == 0 && parts(r, KILN_UI_VK_WHEEL_UP) == 3,
          "high-resolution wheel: three quarters of a notch give no press yet, each asked once as a part (repeat 1):%s",
          join(r.kiln).c_str());
    r = run([] { raw_wheel(30); msg_wheel(30); }, nullptr);
    check(presses(r, KILN_UI_VK_WHEEL_UP) == 1 && r.kiln.size() == 1, "high-resolution wheel: the fourth quarter gives ONE press:%s",
          join(r.kiln).c_str());
    r = run([] {
        raw_wheel(60); msg_wheel(60);       // half a notch up...
        raw_wheel(-60); msg_wheel(-60);     // ...then down: a new notch begins
        raw_wheel(-60); msg_wheel(-60);
    }, nullptr);
    check(presses(r, KILN_UI_VK_WHEEL_DOWN) == 1 && all_presses(r) == 1,
          "high-resolution wheel: a turn the other way starts a new notch (one WheelDown, no WheelUp):%s", join(r.kiln).c_str());
}

void mouse_wheel_bound() {
    fresh();
    kui::g_consume_vk = KILN_UI_VK_WHEEL_UP;  // a binding on Ctrl+WheelUp
    kui::g_consume_mods = KILN_UI_MOD_CTRL;
    hold(true);
    Run r = run([] { raw_wheel(120); msg_wheel(120); }, nullptr);
    check(presses(r, KILN_UI_VK_WHEEL_UP) == 1 && r.kiln.size() == 1 && r.kiln[0].find("mods=1 ") != std::string::npos,
          "bound Ctrl+WheelUp: one press with Ctrl:%s", join(r.kiln).c_str());
    check(!game_has_raw_wheel(r) && !contains(r.game, "020a "),
          "bound Ctrl+WheelUp: kept from the game, raw record and message (the camera does not zoom):%s", game_text(r).c_str());
    r = run([] { msg_wheel(120); raw_wheel(120); }, nullptr);
    check(r.kiln.size() == 1 && !game_has_raw_wheel(r) && !contains(r.game, "020a "),
          "bound Ctrl+WheelUp, message first: one press, both kept from the game:%s", game_text(r).c_str());
    hold(false);
    r = run([] { raw_wheel(120); msg_wheel(120); }, nullptr);
    check(presses(r, KILN_UI_VK_WHEEL_UP) == 1 && game_has_raw_wheel(r) && contains(r.game, "020a "),
          "the same wheel without Ctrl: one press no binding takes; the game gets both (the camera zooms):%s", game_text(r).c_str());
    hold(true);
    r = run([] { raw_wheel(-120); msg_wheel(-120); }, nullptr);
    check(presses(r, KILN_UI_VK_WHEEL_DOWN) == 1 && game_has_raw_wheel(r) && contains(r.game, "020a "),
          "Ctrl+WheelDown, not bound: passes to the game:%s", game_text(r).c_str());
    // A taken press in a record with other input: the game reads the record with only the taken flags (and the wheel's
    // delta) taken out, through its own GetRawInputData import (input_install_iat hooked it).
    r = run([] { raw_wheel(120, 0, 5, -3); msg_wheel(120); }, nullptr);
    check(r.kiln.size() == 1 && r.game == std::vector<std::string>{"00ff mouse 0 5 -3 0"},
          "bound notch in a record with motion: the game gets the motion, without the notch:%s", game_text(r).c_str());
    r = run([] { raw_wheel(120, RI_MOUSE_LEFT_BUTTON_UP); msg_wheel(120); }, nullptr);
    check(r.kiln.size() == 1 && r.game == std::vector<std::string>{"00ff mouse 2 0 0 0"},
          "bound notch in a record with another button's release: the game gets the release, without the notch:%s",
          game_text(r).c_str());
    r = run([] { raw_wheel(120, RI_MOUSE_RIGHT_BUTTON_DOWN | RI_MOUSE_BUTTON_5_UP, -7, 4); msg_wheel(120); }, nullptr);
    check(r.kiln.size() == 2 && r.game == std::vector<std::string>{"00ff mouse 204 -7 4 0"},
          "...with a right press, a Mouse5 release and motion: all three stay, only the notch goes:%s", game_text(r).c_str());
    // Wine's merged message of two taken notches is kept as its two records are.
    fresh();
    r = run([] { raw_wheel(120); raw_wheel(120); msg_wheel(240); }, nullptr);
    check(presses(r, KILN_UI_VK_WHEEL_UP) == 2 && r.game.empty(),
          "bound Ctrl+WheelUp, two records and one merged +240 message: two presses, none reaches the game:%s",
          game_text(r).c_str());
    // A high-resolution wheel on a bound chord: each part of a notch is asked (repeat 1) and kept like the notch.
    fresh();
    kui::g_consume_vk = KILN_UI_VK_WHEEL_DOWN;
    r = run([] {
        for (int i = 0; i < 8; ++i) { raw_wheel(-30); msg_wheel(-30); }
    }, nullptr);
    size_t to_game = count_prefix(r.game, "00ff ") + count_prefix(r.game, "020a ");
    check(presses(r, KILN_UI_VK_WHEEL_DOWN) == 2 && parts(r, KILN_UI_VK_WHEEL_DOWN) == 6 && to_game == 0,
          "bound Ctrl+WheelDown, high resolution: two presses, six parts asked; none of the 16 messages reaches the game "
          "(%zu)", to_game);
    // The binding gone: the very next part is asked again and passes
    kui::g_consume_vk = 0;
    r = run([] {
        for (int i = 0; i < 4; ++i) { raw_wheel(-30); msg_wheel(-30); }
    }, nullptr);
    to_game = count_prefix(r.game, "00ff ") + count_prefix(r.game, "020a ");
    check(presses(r, KILN_UI_VK_WHEEL_DOWN) == 1 && to_game == 8, "unbound again: every part reaches the game at once (%zu of 8)",
          to_game);
    // Review finding 3: Ctrl+WheelUp taken once, then the binding gone, then a high-resolution wheel going back and forth
    // with Ctrl (each turn the other way starts a new notch, none completes): nothing may stay kept.
    fresh();
    kui::g_consume_vk = KILN_UI_VK_WHEEL_UP;
    run([] { raw_wheel(120); msg_wheel(120); }, nullptr);
    kui::g_consume_vk = 0;
    r = run([] {
        for (int i = 0; i < 50; ++i) { raw_wheel(30); msg_wheel(30); raw_wheel(-30); msg_wheel(-30); }
    }, nullptr);
    check(r.game.size() == 200 && all_presses(r) == 0,
          "the binding gone, 100 parts back and forth with Ctrl: all 200 reach the game, no press (%zu reached it)", r.game.size());
    // Review finding 2: a twin carries the same message time. A raw record whose message never came, taken at one time,
    // and an unbound message 150 ms of message time later are two inputs: the second is dispatched and reaches the game.
    fresh();
    kui::g_consume_vk = KILN_UI_VK_WHEEL_UP;
    r = run([] {
        post_pump(WM_NULL, 0, 0);  // this thread's message time: now
        hold(true);
        raw_wheel(120);  // taken by Ctrl+WheelUp; its message never comes
        hold(false);
        Sleep(150);
        post_pump(WM_MOUSEWHEEL, wheel_w(120), 0);  // another turn, without Ctrl
    }, nullptr);
    check(presses(r, KILN_UI_VK_WHEEL_UP) == 2 && r.game == std::vector<std::string>{"020a 780000 0"},
          "a message 150 ms after a lone taken record is not its twin: two presses, the unbound one reaches the game:%s%s",
          join(r.kiln).c_str(), game_text(r).c_str());
    hold(false);
    kui::g_consume_mods = ~0u;
}

// Without the GetRawInputData hook (the game's import not found): a record with a taken press and other input reaches the
// game whole, so its other input is never lost; its message is still kept. A record with only the press is kept whole.
void mouse_mixed_without_hook() {
    fresh();
    kui::g_consume_vk = KILN_UI_VK_WHEEL_UP;
    kui::g_consume_mods = KILN_UI_MOD_CTRL;
    hold(true);
    Run r = run([] { raw_wheel(120, 0, 5, -3); msg_wheel(120); }, nullptr);
    check(r.kiln.size() == 1 && r.game == std::vector<std::string>{"00ff mouse 400 5 -3 120"},
          "no import to edit: a taken notch with motion reaches the game whole (motion kept), its message is kept:%s",
          game_text(r).c_str());
    r = run([] { raw_wheel(120); msg_wheel(120); }, nullptr);
    check(r.kiln.size() == 1 && r.game.empty(), "no import to edit: a record with only the taken notch is still kept:%s",
          game_text(r).c_str());
    hold(false);
    kui::g_consume_vk = 0;
    kui::g_consume_mods = ~0u;
}

void mouse_buttons() {
    fresh();
    Run r = run([] {
        send(WM_INPUT, RIM_INPUT, raw_mouse(RI_MOUSE_BUTTON_4_DOWN));
        send(WM_XBUTTONDOWN, MAKEWPARAM(MK_XBUTTON1, XBUTTON1), 0);
        send(WM_INPUT, RIM_INPUT, raw_mouse(RI_MOUSE_BUTTON_4_UP));
        send(WM_XBUTTONUP, MAKEWPARAM(0, XBUTTON1), 0);
    }, nullptr);
    check(presses(r, VK_XBUTTON1, true) == 1 && presses(r, VK_XBUTTON1, false) == 1 && r.kiln.size() == 2,
          "Mouse4 from raw input and WM_XBUTTONDOWN: ONE press and ONE release:%s", join(r.kiln).c_str());
    check(r.game.size() == 4, "Mouse4, not bound: the game gets all four (%zu):%s", r.game.size(), game_text(r).c_str());
    r = run([] {
        send(WM_XBUTTONDOWN, MAKEWPARAM(MK_XBUTTON2, XBUTTON2), 0);
        send(WM_INPUT, RIM_INPUT, raw_mouse(RI_MOUSE_BUTTON_5_DOWN));
        send(WM_XBUTTONUP, MAKEWPARAM(0, XBUTTON2), 0);
        send(WM_INPUT, RIM_INPUT, raw_mouse(RI_MOUSE_BUTTON_5_UP));
    }, nullptr);
    check(presses(r, VK_XBUTTON2, true) == 1 && presses(r, VK_XBUTTON2, false) == 1 && r.kiln.size() == 2,
          "Mouse5, message before raw: ONE press and ONE release:%s", join(r.kiln).c_str());
    r = run([] {
        send(WM_INPUT, RIM_INPUT, raw_mouse(RI_MOUSE_MIDDLE_BUTTON_DOWN));
        send(WM_MBUTTONDOWN, MK_MBUTTON, 0);
        send(WM_INPUT, RIM_INPUT, raw_mouse(RI_MOUSE_MIDDLE_BUTTON_UP));
        send(WM_MBUTTONUP, 0, 0);
        send(WM_XBUTTONDBLCLK, MAKEWPARAM(MK_XBUTTON1, XBUTTON1), 0);  // a double click is a press, not a repeat
        send(WM_INPUT, RIM_INPUT, raw_mouse(RI_MOUSE_BUTTON_4_DOWN));
        send(WM_XBUTTONUP, MAKEWPARAM(0, XBUTTON1), 0);
        send(WM_INPUT, RIM_INPUT, raw_mouse(RI_MOUSE_BUTTON_4_UP));
    }, nullptr);
    check(presses(r, VK_MBUTTON, true) == 1 && presses(r, VK_MBUTTON, false) == 1 && presses(r, VK_XBUTTON1, true) == 1 &&
              r.kiln.size() == 4 && !contains(r.kiln, "vk=5 scan=0 mods=0 down=1 repeat=1"),
          "MouseMiddle once each way; a double click of Mouse4 one press:%s", join(r.kiln).c_str());
    r = run([] {
        send(WM_INPUT, RIM_INPUT, raw_mouse(RI_MOUSE_LEFT_BUTTON_DOWN));
        send(WM_LBUTTONDOWN, MK_LBUTTON, 0);
        send(WM_INPUT, RIM_INPUT, raw_mouse(RI_MOUSE_RIGHT_BUTTON_DOWN | RI_MOUSE_LEFT_BUTTON_UP));
        send(WM_LBUTTONUP, 0, 0);
        send(WM_RBUTTONDOWN, MK_RBUTTON, 0);
        send(WM_RBUTTONUP, 0, 0);
        send(WM_INPUT, RIM_INPUT, raw_mouse(RI_MOUSE_RIGHT_BUTTON_UP));
    }, nullptr);
    check(r.kiln.empty() && r.game.size() == 7, "left and right clicks are never key presses (%zu) and all reach the game",
          r.kiln.size());

    // Shift+Mouse4 bound
    fresh();
    kui::g_consume_vk = VK_XBUTTON1;
    kui::g_consume_mods = KILN_UI_MOD_SHIFT;
    hold(false, true);
    r = run([] {
        send(WM_INPUT, RIM_INPUT, raw_mouse(RI_MOUSE_BUTTON_4_DOWN));
        send(WM_XBUTTONDOWN, MAKEWPARAM(MK_XBUTTON1 | MK_SHIFT, XBUTTON1), 0);
        send(WM_INPUT, RIM_INPUT, raw_mouse(RI_MOUSE_BUTTON_4_UP));
        send(WM_XBUTTONUP, MAKEWPARAM(MK_SHIFT, XBUTTON1), 0);
    }, nullptr);
    check(presses(r, VK_XBUTTON1, true) == 1 && r.kiln.size() == 2 && r.kiln[0].find("mods=2 ") != std::string::npos,
          "bound Shift+Mouse4: one press with Shift, one release:%s", join(r.kiln).c_str());
    check(r.game == std::vector<std::string>{"00ff mouse 80 0 0 0", "020c 10004 0"},
          "bound Shift+Mouse4: the game gets neither press, both releases:%s", game_text(r).c_str());
    r = run([] {
        send(WM_XBUTTONDOWN, MAKEWPARAM(MK_XBUTTON1 | MK_SHIFT, XBUTTON1), 0);
        send(WM_INPUT, RIM_INPUT, raw_mouse(RI_MOUSE_BUTTON_4_DOWN | RI_MOUSE_BUTTON_4_UP));  // a fast click in one record
        send(WM_XBUTTONUP, MAKEWPARAM(MK_SHIFT, XBUTTON1), 0);
    }, nullptr);
    check(presses(r, VK_XBUTTON1, true) == 1 && r.game == std::vector<std::string>{"020c 10004 0"},
          "bound Shift+Mouse4, message first and a press with its release in one record: one press, the game gets "
          "the release message only:%s", game_text(r).c_str());
    hold(false);
    r = run([] {
        send(WM_INPUT, RIM_INPUT, raw_mouse(RI_MOUSE_BUTTON_4_DOWN));
        send(WM_XBUTTONDOWN, MAKEWPARAM(MK_XBUTTON1, XBUTTON1), 0);
        send(WM_INPUT, RIM_INPUT, raw_mouse(RI_MOUSE_BUTTON_4_UP));
        send(WM_XBUTTONUP, MAKEWPARAM(0, XBUTTON1), 0);
    }, nullptr);
    check(presses(r, VK_XBUTTON1, true) == 1 && r.game.size() == 4, "Mouse4 without Shift: not taken, the game gets all four:%s",
          game_text(r).c_str());
    uint32_t mods = 0;
    kui::input_take_pressed(&mods);
    hold(false, true);
    send(WM_INPUT, RIM_INPUT, raw_mouse(RI_MOUSE_BUTTON_4_DOWN));
    send(WM_INPUT, RIM_INPUT, raw_mouse(RI_MOUSE_BUTTON_4_UP));
    send(WM_INPUT, RIM_INPUT, raw_mouse(RI_MOUSE_WHEEL, 0, 0, 120));
    check(kui::input_take_pressed(&mods) == 0, "take_pressed_key stays keyboard only (no mouse button, no notch)");
    hold(false);
    kui::g_consume_vk = 0;
    kui::g_consume_mods = ~0u;
}

void mouse_captured() {
    fresh();
    kui::g_menu_open = true;  // a Kiln screen has the input
    Run r = run([] {
        raw_wheel(120);
        msg_wheel(120);
        send(WM_INPUT, RIM_INPUT, raw_mouse(RI_MOUSE_BUTTON_4_DOWN));
        send(WM_XBUTTONDOWN, MAKEWPARAM(MK_XBUTTON1, XBUTTON1), 0);
        send(WM_INPUT, RIM_INPUT, raw_mouse(RI_MOUSE_BUTTON_4_UP));
        send(WM_XBUTTONUP, MAKEWPARAM(0, XBUTTON1), 0);
    }, nullptr);
    check(presses(r, KILN_UI_VK_WHEEL_UP) == 1 && presses(r, VK_XBUTTON1) == 1 && r.kiln.size() == 3 &&
              count_prefix(r.kiln, "vk=") == static_cast<size_t>(std::count_if(r.kiln.begin(), r.kiln.end(), [](const std::string& x) {
                  return x.find("captured=1") != std::string::npos;
              })),
          "Kiln captures input: one notch and one click, each once, with captured 1 (bindings do not fire on it; the Keys "
          "page takes it):%s", join(r.kiln).c_str());
    check(!game_has_raw_wheel(r) && !contains(r.game, "020a ") && !contains(r.game, "020b ") &&
              r.game.empty(),
          "Kiln captures input: neither the notch, the Mouse4 press, nor its paired release leaks to the game:%s",
          game_text(r).c_str());
    kui::g_menu_open = false;

    // Pre-capture press: if Mouse4 went down in play before Kiln captured, its release still reaches the game so
    // the game never keeps Mouse4 stuck held down.
    fresh();
    Run pre = run([] {
        send(WM_INPUT, RIM_INPUT, raw_mouse(RI_MOUSE_BUTTON_4_DOWN));
        send(WM_XBUTTONDOWN, MAKEWPARAM(MK_XBUTTON1, XBUTTON1), 0);
        kui::g_menu_open = true;
        send(WM_INPUT, RIM_INPUT, raw_mouse(RI_MOUSE_BUTTON_4_UP));
        send(WM_XBUTTONUP, MAKEWPARAM(0, XBUTTON1), 0);
        kui::g_menu_open = false;
    }, nullptr);
    check(pre.game == std::vector<std::string>{"00ff mouse 40 0 0 0", "020b 10020 0", "00ff mouse 80 0 0 0", "020c 10000 0"},
          "pre-capture Mouse4 press: both its press in play and its release during capture reach the game:%s",
          game_text(pre).c_str());

    // a Kiln panel next to a game screen has the mouse over it: the wheel is the panel's, no press
    fresh();
    kui::g_hover_panels = 1;
    kui::g_want_mouse = true;
    kui::g_demand = 1;
    r = run([] { raw_wheel(120); msg_wheel(120); }, nullptr);
    check(r.kiln.empty() && r.game.empty(), "over a Kiln panel the wheel is the panel's: no press, not the game's:%s",
          join(r.kiln).c_str());
    kui::g_hover_panels = 0;
    kui::g_want_mouse = false;
    kui::g_demand = 0;
}

// ---- who gets mouse presses: subscribe_key (keyboard only, as before) and subscribe_key_ex(KILN_UI_KEYS_MOUSE) ----
struct KeyLog {
    std::vector<std::string> lines;
    uint32_t take_vk = 0;   // the press this subscriber takes
    bool take_all = false;  // a plugin that takes every press it gets
};
bool KILN_CALL key_collect(const KilnUiKey* k, void* user) {
    auto* log = static_cast<KeyLog*>(user);
    char b[48];
    std::snprintf(b, sizeof b, "vk=%u down=%u", k->vk, k->down);
    log->lines.push_back(b);
    return log->take_all || (k->down && k->vk == log->take_vk);
}
bool has_code_above_ff_or_button(const std::vector<std::string>& lines) {
    for (const auto& x : lines) {
        unsigned vk = 0;
        if (std::sscanf(x.c_str(), "vk=%u", &vk) == 1 && (vk > 0xFF || vk == VK_MBUTTON || vk == VK_XBUTTON1 || vk == VK_XBUTTON2))
            return true;
    }
    return false;
}
void play_mouse_all() {
    raw_wheel(120);
    msg_wheel(120);
    raw_wheel(-120);
    msg_wheel(-120);
    send(WM_INPUT, RIM_INPUT, raw_mouse(RI_MOUSE_BUTTON_4_DOWN));
    send(WM_XBUTTONDOWN, MAKEWPARAM(MK_XBUTTON1, XBUTTON1), 0);
    send(WM_INPUT, RIM_INPUT, raw_mouse(RI_MOUSE_BUTTON_4_UP));
    send(WM_XBUTTONUP, MAKEWPARAM(0, XBUTTON1), 0);
    send(WM_INPUT, RIM_INPUT, raw_mouse(RI_MOUSE_MIDDLE_BUTTON_DOWN));
    send(WM_MBUTTONDOWN, MK_MBUTTON, 0);
    send(WM_INPUT, RIM_INPUT, raw_mouse(RI_MOUSE_MIDDLE_BUTTON_UP));
    send(WM_MBUTTONUP, 0, 0);
}
struct Leaving {
    KilnHandle handle = 0;
    int calls = 0;
    KilnResult left = -1;
};
bool KILN_CALL take_and_leave(const KilnUiKey* k, void* user) {
    auto* l = static_cast<Leaving*>(user);
    ++l->calls;
    if (k->vk == VK_XBUTTON1 && k->down) {
        l->left = kui::keys_unsubscribe(l->handle);
        return true;
    }
    return false;
}
void mouse_subscribers() {
    fresh();
    // A plugin built before 0.2.0-dev.27 (subscribe_key) that takes every press it gets: alone, it changes nothing for
    // the mouse, and Kiln makes no mouse press at all.
    KeyLog old_plugin;
    old_plugin.take_all = true;
    KilnHandle old_h = 0, new_h = 0;
    check(kui::keys_subscribe(11, &key_collect, &old_plugin, 0, &old_h) == KILN_OK, "a subscribe_key subscriber");
    Run r = run(&play_mouse_all, nullptr);
    check(old_plugin.lines.empty(), "subscribe_key: no mouse press, no wheel code (%zu calls)", old_plugin.lines.size());
    check(r.kiln.empty(), "no KILN_UI_KEYS_MOUSE subscriber: no mouse press is made at all (%zu)", r.kiln.size());
    check(r.game.size() == 12 && count_prefix(r.game, "020a ") == 2 && game_has_raw_wheel(r),
          "...and the game gets every record and message untouched (%zu of 12):%s", r.game.size(), game_text(r).c_str());
    r = run([] {
        send(WM_INPUT, RIM_INPUT, raw_key(0x43, RI_KEY_MAKE, VK_F9));
        send(WM_INPUT, RIM_INPUT, raw_key(0x43, RI_KEY_BREAK, VK_F9));
    }, nullptr);
    check(old_plugin.lines == std::vector<std::string>{"vk=120 down=1", "vk=120 down=0"} && r.game.size() == 1,
          "subscribe_key still gets keyboard keys and still takes the press it wants:%s", join(old_plugin.lines).c_str());

    // Kiln.Ui's way: subscribe_key_ex with KILN_UI_KEYS_MOUSE, next to the old plugin in the same process.
    KeyLog bindings;
    bindings.take_vk = KILN_UI_VK_WHEEL_UP;  // a binding on WheelUp
    check(kui::keys_subscribe(12, &key_collect, &bindings, KILN_UI_KEYS_MOUSE, &new_h) == KILN_OK,
          "a subscribe_key_ex(KILN_UI_KEYS_MOUSE) subscriber");
    old_plugin.lines.clear();
    r = run(&play_mouse_all, nullptr);
    check(old_plugin.lines.empty(), "the subscribe_key subscriber still gets no mouse press (%zu calls), so it cannot take one",
          old_plugin.lines.size());
    check(!has_code_above_ff_or_button(old_plugin.lines), "...no wheel code and no button code reached it");
    check(bindings.lines == std::vector<std::string>{"vk=256 down=1", "vk=257 down=1", "vk=5 down=1", "vk=5 down=0", "vk=4 down=1",
                                                     "vk=4 down=0"},
          "the KILN_UI_KEYS_MOUSE subscriber gets each notch and click once:%s", join(bindings.lines).c_str());
    check(r.game.size() == 10 && count_prefix(r.game, "020a ") == 1 && count_prefix(r.game, "00ff mouse 400 ") == 1,
          "the notch it took is kept from the game (record and message), the rest passes (%zu of 12):%s", r.game.size(),
          game_text(r).c_str());
    bindings.lines.clear();
    old_plugin.take_all = false;
    send(WM_INPUT, RIM_INPUT, raw_key(0x43, RI_KEY_MAKE, VK_F9));
    send(WM_INPUT, RIM_INPUT, raw_key(0x43, RI_KEY_BREAK, VK_F9));
    check(bindings.lines.size() == 2 && old_plugin.lines.size() == 2, "a keyboard key reaches both");
    KeyLog bad;
    KilnHandle bad_h = 0;
    check(kui::keys_subscribe(13, &key_collect, &bad, KILN_UI_KEYS_PAD, &bad_h) == KILN_OK &&
              kui::keys_unsubscribe(bad_h) == KILN_OK, "subscribe_key_ex accepts the controller flag");
    check(kui::keys_subscribe(13, &key_collect, &bad, 4, &bad_h) == KILN_ERR_INVALID_ARGUMENT &&
              kui::keys_subscribe(13, &key_collect, &bad, KILN_UI_KEYS_MOUSE | 0x80000000u, &bad_h) == KILN_ERR_INVALID_ARGUMENT &&
              kui::keys_subscribe(13, nullptr, &bad, KILN_UI_KEYS_MOUSE, &bad_h) == KILN_ERR_INVALID_ARGUMENT,
          "subscribe_key_ex refuses flags it does not know and a missing callback");

    // The last KILN_UI_KEYS_MOUSE subscriber gone: the mouse passes untouched again.
    check(kui::keys_unsubscribe(new_h) == KILN_OK && kui::keys_unsubscribe(new_h) == KILN_ERR_NOT_FOUND,
          "unsubscribe, once");
    fresh();
    r = run([] { raw_wheel(120); msg_wheel(120); }, nullptr);
    check(r.kiln.empty() && r.game.size() == 2, "no KILN_UI_KEYS_MOUSE subscriber left: no press, the game gets both (%zu)",
          r.game.size());

    // Review finding 5: the only mouse subscriber takes a raw Mouse4 press and leaves inside its callback. The press's
    // message comes after: the decision still stands, so the game gets neither form of the press.
    static Leaving leaving;
    leaving = {};
    check(kui::keys_subscribe(14, &take_and_leave, &leaving, KILN_UI_KEYS_MOUSE, &leaving.handle) == KILN_OK,
          "a sole mouse subscriber that leaves when it takes Mouse4");
    r = run([] {
        send(WM_INPUT, RIM_INPUT, raw_mouse(RI_MOUSE_BUTTON_4_DOWN));
        send(WM_XBUTTONDOWN, MAKEWPARAM(MK_XBUTTON1, XBUTTON1), 0);
        send(WM_INPUT, RIM_INPUT, raw_mouse(RI_MOUSE_BUTTON_4_UP));
        send(WM_XBUTTONUP, MAKEWPARAM(0, XBUTTON1), 0);
        raw_wheel(120);
        msg_wheel(120);
    }, nullptr);
    check(leaving.calls == 1 && leaving.left == KILN_OK, "it took the press and unsubscribed inside its callback (%d calls, %d)",
          leaving.calls, leaving.left);
    check(r.game == std::vector<std::string>{"00ff mouse 80 0 0 0", "020c 10000 0", "00ff mouse 400 0 0 120", "020a 780000 a000a"},
          "the press's message is kept as its record was; the releases and a later notch reach the game:%s", game_text(r).c_str());
    kui::keys_unsubscribe(old_h);
}

void mouse_key_names() {
    const struct {
        uint32_t vk;
        const char* name;
    } names[] = {{VK_MBUTTON, "MouseMiddle"}, {VK_XBUTTON1, "Mouse4"}, {VK_XBUTTON2, "Mouse5"},
                 {KILN_UI_VK_WHEEL_UP, "WheelUp"}, {KILN_UI_VK_WHEEL_DOWN, "WheelDown"},
                 {KILN_UI_VK_WHEEL_LEFT, "WheelLeft"}, {KILN_UI_VK_WHEEL_RIGHT, "WheelRight"}};
    for (const auto& n : names) {
        char b[32];
        kui::key_name(n.vk, b, sizeof b);
        check(std::strcmp(b, n.name) == 0, "key_name(0x%x) = %s (%s)", n.vk, n.name, b);
    }
}

// GitHub issue 33: the key left of 1 on a UK layout (scan 0x29, VK_OEM_8) reaches Kiln's key handling with its scan
// code from raw input and from the window's key message alike, so a "Backquote" binding (key_names.h) can find its place;
// key_name names VK_OEM_8.
void layout_scan_codes() {
    kui::g_kiln_keys.clear();
    send(WM_INPUT, RIM_INPUT, raw_key(0x29, RI_KEY_MAKE, VK_OEM_8));
    send(WM_INPUT, RIM_INPUT, raw_key(0x29, RI_KEY_BREAK, VK_OEM_8));
    check(kui::g_kiln_keys.size() == 2 && kui::g_kiln_keys[0].rfind("vk=223 scan=29 ", 0) == 0,
          "raw input: the UK backquote key arrives as VK_OEM_8 with scan code 0x29 (%s)",
          kui::g_kiln_keys.empty() ? "nothing" : kui::g_kiln_keys[0].c_str());
    const RAWINPUTDEVICE remove{1, 6, RIDEV_REMOVE, nullptr};
    check(RegisterRawInputDevices(&remove, 1, sizeof remove), "raw keyboard unregistered (key messages only)");
    kui::g_kiln_keys.clear();
    send(WM_KEYDOWN, VK_OEM_8, key_l(0x29, false, false));
    send(WM_KEYUP, VK_OEM_8, key_l(0x29, false, true));
    check(kui::g_kiln_keys.size() == 2 && kui::g_kiln_keys[0].rfind("vk=223 scan=29 ", 0) == 0,
          "key message: the UK backquote key arrives as VK_OEM_8 with scan code 0x29 (%s)",
          kui::g_kiln_keys.empty() ? "nothing" : kui::g_kiln_keys[0].c_str());
    const RAWINPUTDEVICE add{1, 6, 0, nullptr};
    check(RegisterRawInputDevices(&add, 1, sizeof add), "raw keyboard registered again");
    char b[32];
    kui::key_name(VK_OEM_8, b, sizeof b);
    check(std::strcmp(b, "Oem8") == 0 && kui::keys::matches(0xC0, VK_OEM_8, 0x29) && !kui::keys::matches(0xC0, VK_OEM_3, 0x28),
          "key_name(VK_OEM_8) = Oem8 (%s), and Backquote is the key at 0x29, not UK's ' key", b);
}

}  // namespace

// ---- the overlay's replay into ImGui as a Kiln screen opens (input_capture_changed, input_replay) ----
int imgui_presses(int button) {
    int n = 0;
    for (const ImGuiInputEvent& e : ImGui::GetCurrentContext()->InputEventsQueue)
        if (e.Type == ImGuiInputEventType_MouseButton && e.MouseButton.Button == button && e.MouseButton.Down) ++n;
    return n;
}
std::string imgui_positions() {
    std::string s;
    for (const ImGuiInputEvent& e : ImGui::GetCurrentContext()->InputEventsQueue)
        if (e.Type == ImGuiInputEventType_MousePos) {
            char b[48];
            std::snprintf(b, sizeof b, " (%.0f, %.0f)", e.MousePos.PosX, e.MousePos.PosY);
            s += b;
        }
    return s;
}
void imgui_events_taken() { ImGui::GetCurrentContext()->InputEventsQueue.resize(0); }
// Where each press of `button` lands: the last position queued before it (" (x, y)" each press, " (nowhere)" for Dear
// ImGui's no-position, " (unmoved)" when this batch queued none: the pointer Dear ImGui already had).
std::string imgui_press_positions(int button = 0) {
    std::string s;
    bool have = false;
    float x = 0, y = 0;
    for (const ImGuiInputEvent& e : ImGui::GetCurrentContext()->InputEventsQueue) {
        if (e.Type == ImGuiInputEventType_MousePos) {
            have = true;
            x = e.MousePos.PosX;
            y = e.MousePos.PosY;
        } else if (e.Type == ImGuiInputEventType_MouseButton && e.MouseButton.Button == button && e.MouseButton.Down) {
            char b[48];
            if (!have) std::snprintf(b, sizeof b, " (unmoved)");
            else if (x <= -FLT_MAX || y <= -FLT_MAX) std::snprintf(b, sizeof b, " (nowhere)");
            else std::snprintf(b, sizeof b, " (%.0f, %.0f)", x, y);
            s += b;
        }
    }
    return s;
}
bool imgui_focus_lost_queued() {
    for (const ImGuiInputEvent& e : ImGui::GetCurrentContext()->InputEventsQueue)
        if (e.Type == ImGuiInputEventType_Focus && !e.AppFocused.Focused) return true;
    return false;
}
bool under_wine() { return GetProcAddress(GetModuleHandleW(L"ntdll.dll"), "wine_get_version") != nullptr; }

// Since 0.2.0-dev.32.17 (Ugano27: a click in a Kiln menu did not land where Kiln's cursor was drawn; pointer_space.h):
// Kiln's pointer is the one Dear ImGui draws and hit-tests, whatever the button message's own position, the window's DPI
// scaling, a leave or a focus loss in the click's batch; a press that reached the window as a raw record only counts once.
// Capture is on; Kiln's pointer is at (150, 100) (raw motion) when this starts.
void replay_pointer_cases() {
    // a press carries its button only: Kiln's pointer moved by raw motion (no WM_MOUSEMOVE for 250 ms) while the system
    // cursor stayed (the game recentred it before the screen opened): the press lands where Kiln draws the cursor
    Sleep(300);
    send(WM_INPUT, RIM_INPUT, raw_mouse(0, 30, 0));
    send(WM_LBUTTONDOWN, MK_LBUTTON, MAKELPARAM(960, 540));
    send(WM_LBUTTONUP, 0, MAKELPARAM(960, 540));
    kui::input_replay();
    std::string at = imgui_press_positions();
    check(at == " (180, 100)", "a press lands at Kiln's pointer (180, 100), not at its message's own place (960, 540):%s", at.c_str());
    imgui_events_taken();

    // The system cursor can also move over the game's non-client border/title bar while Kiln's raw pointer is
    // elsewhere. That position must not replace the drawn pointer, just as a leave must not clear it, and sustained
    // raw deltas while outside the client area must not hijack Kiln's cursor either.
    send(WM_NCMOUSEMOVE, HTCAPTION, MAKELPARAM(-10, -10));
    send(WM_INPUT, RIM_INPUT, raw_mouse(0, 40, 0));
    Sleep(270);
    send(WM_INPUT, RIM_INPUT, raw_mouse(0, 40, 0));
    send(WM_LBUTTONDOWN, MK_LBUTTON, MAKELPARAM(180, 100));
    send(WM_LBUTTONUP, 0, MAKELPARAM(180, 100));
    kui::input_replay();
    at = imgui_press_positions();
    check(at == " (unmoved)", "a non-client move and off-client raw motion do not move Kiln's drawn pointer before a press:%s", at.c_str());
    imgui_events_taken();

    // the system cursor leaves the window (a second monitor, the game's own TrackMouseEvent) in the click's batch:
    // Dear ImGui would have no position for the press
    send(WM_MOUSEMOVE, 0, MAKELPARAM(300, 300));
    send(WM_MOUSELEAVE, 0, 0);
    send(WM_LBUTTONDOWN, MK_LBUTTON, MAKELPARAM(300, 300));
    send(WM_LBUTTONUP, 0, MAKELPARAM(300, 300));
    kui::input_replay();
    at = imgui_press_positions();
    check(at == " (300, 300)", "a leave in the click's batch: the press still lands at Kiln's pointer (300, 300):%s", at.c_str());
    imgui_events_taken();

    // A batch with WM_MOUSEMOVE followed by WM_MOUSELEAVE and raw input must stay outside-client afterwards
    send(WM_MOUSEMOVE, 0, MAKELPARAM(310, 300));
    send(WM_MOUSELEAVE, 0, 0);
    send(WM_INPUT, RIM_INPUT, raw_mouse(0, 40, 0));
    kui::input_replay();
    imgui_events_taken();
    Sleep(270);
    send(WM_INPUT, RIM_INPUT, raw_mouse(0, 40, 0));
    kui::input_replay();
    check(imgui_positions().empty(), "after move+leave+raw batch, sustained raw motion outside client stays blocked:%s",
          imgui_positions().c_str());
    imgui_events_taken();

    // a focus loss in the click's batch: Dear ImGui clears the mouse at the end of the frame with the loss, a press of
    // that frame with it; the press waits a frame and lands at Kiln's pointer, given back to Dear ImGui first
    send(WM_MOUSEMOVE, 0, MAKELPARAM(400, 300));
    kui::input_replay();
    imgui_events_taken();
    send(WM_KILLFOCUS, 0, 0);
    send(WM_LBUTTONDOWN, MK_LBUTTON, MAKELPARAM(400, 300));
    send(WM_LBUTTONUP, 0, MAKELPARAM(400, 300));
    kui::input_replay();
    const int with_loss = imgui_presses(0);
    const bool loss = imgui_focus_lost_queued();
    imgui_events_taken();
    kui::input_replay();
    at = imgui_press_positions();
    check(loss && with_loss == 0 && at == " (400, 300)",
          "a press after a focus loss in one batch: not in the loss's frame (%d presses there), the next one at Kiln's pointer:%s",
          with_loss, at.c_str());
    imgui_events_taken();
    send(WM_SETFOCUS, 0, 0);
    kui::input_replay();
    imgui_events_taken();

    // Reverse order: the press precedes the loss in the same batch. It must not be cleared by that frame either.
    send(WM_LBUTTONDOWN, MK_LBUTTON, MAKELPARAM(400, 300));
    send(WM_LBUTTONUP, 0, MAKELPARAM(400, 300));
    send(WM_KILLFOCUS, 0, 0);
    kui::input_replay();
    const int before_loss = imgui_presses(0);
    imgui_events_taken();
    kui::input_replay();
    check(before_loss == 0 && imgui_presses(0) == 1,
          "a press before a focus loss in one batch survives on the next frame (%d with loss, %d next)",
          before_loss, imgui_presses(0));
    imgui_events_taken();
    send(WM_SETFOCUS, 0, 0);
    kui::input_replay();
    imgui_events_taken();

    // a press that reached the window as its raw record only (the system cursor was outside the game window): one
    // press, once its message has had kRawWaitMs to come, where Kiln's pointer is
    Sleep(100);  // message times apart from the sent messages above
    post_pump(WM_INPUT, RIM_INPUT, raw_mouse(RI_MOUSE_LEFT_BUTTON_DOWN));
    post_pump(WM_INPUT, RIM_INPUT, raw_mouse(RI_MOUSE_LEFT_BUTTON_UP));
    kui::input_replay();
    const int waiting = imgui_presses(0);
    Sleep(150);
    kui::input_replay();
    const int raw_only = imgui_presses(0);
    at = imgui_press_positions();
    check(waiting == 0 && raw_only == 1 && at == " (unmoved)",
          "a raw-only press: 1 press after its wait (%d at once, %d after), at Kiln's pointer:%s", waiting, raw_only, at.c_str());
    imgui_events_taken();

    // a press with both its raw record and its message, in either order: one press
    for (const bool raw_first : {true, false}) {
        Sleep(100);
        const LPARAM down = raw_mouse(RI_MOUSE_LEFT_BUTTON_DOWN), up = raw_mouse(RI_MOUSE_LEFT_BUTTON_UP);
        if (raw_first) post_pump(WM_INPUT, RIM_INPUT, down);
        post_pump(WM_LBUTTONDOWN, MK_LBUTTON, MAKELPARAM(400, 300));
        if (!raw_first) post_pump(WM_INPUT, RIM_INPUT, down);
        if (raw_first) post_pump(WM_INPUT, RIM_INPUT, up);
        post_pump(WM_LBUTTONUP, 0, MAKELPARAM(400, 300));
        if (!raw_first) post_pump(WM_INPUT, RIM_INPUT, up);
        kui::input_replay();
        Sleep(150);
        kui::input_replay();
        check(imgui_presses(0) == 1, "a press with its raw record %s its message: 1 press (%d)", raw_first ? "before" : "after",
              imgui_presses(0));
        imgui_events_taken();
    }

    // Windows scales the window (a "System" DPI override at 150 %): a 2560x1440 client area for a 3840x2160 picture
    ImGui::GetIO().DisplaySize = ImVec2(3840, 2160);
    send(WM_SIZE, SIZE_RESTORED, MAKELPARAM(2560, 1440));
    send(WM_MOUSEMOVE, 0, MAKELPARAM(1417, 548));
    send(WM_LBUTTONDOWN, MK_LBUTTON, MAKELPARAM(1417, 548));
    send(WM_LBUTTONUP, 0, MAKELPARAM(1417, 548));
    kui::input_replay();
    at = imgui_press_positions();
    check(at == " (2126, 822)", "150 %%: a click at (1417, 548) of a 2560x1440 client area lands at (2126, 822) of the picture:%s",
          at.c_str());
    imgui_events_taken();
    // the same picture, unscaled (100 %, or the game's own DPI awareness): positions as they are; a minimised window's
    // WM_SIZE (0x0) changes nothing
    send(WM_SIZE, SIZE_RESTORED, MAKELPARAM(3840, 2160));
    send(WM_SIZE, SIZE_MINIMIZED, 0);
    send(WM_MOUSEMOVE, 0, MAKELPARAM(1417, 548));
    send(WM_LBUTTONDOWN, MK_LBUTTON, MAKELPARAM(1417, 548));
    send(WM_LBUTTONUP, 0, MAKELPARAM(1417, 548));
    kui::input_replay();
    at = imgui_press_positions();
    check(at == " (1417, 548)", "100 %%: a click at (1417, 548) lands there:%s", at.c_str());
    imgui_events_taken();
    ImGui::GetIO().DisplaySize = ImVec2(1920, 1080);
    send(WM_SIZE, SIZE_RESTORED, MAKELPARAM(1920, 1080));

    // pointer-api begin (input_new_frame, since 0.2.0-dev.32.17)
    // the Win32 backend's own position (the system cursor: its fallback when no WM_MOUSEMOVE tracks the window) after the
    // replay: dropped while Kiln has the mouse and its own pointer
    kui::input_new_frame(1920, 1080, [] { ImGui::GetIO().AddMousePosEvent(960, 540); });
    at = imgui_positions();
    check(at.empty(), "while Kiln has the mouse and a pointer, the backend's system-cursor position is dropped:%s", at.c_str());
    imgui_events_taken();
    // pointer-api end
}

// A window closes with its text field in use and nothing else is drawn: no frame builds ImGui's flag again, so the end of the
// capture lets go of it. A capture that goes on keeps it.
void replay_typing() {
    kui::g_interactive = 1;
    kui::input_capture_changed();
    kui::g_text_input = true;  // the last drawn frame's io.WantTextInput
    kui::input_capture_changed();
    check(kui::g_text_input.load(), "a text field keeps the keyboard while its window is open");
    kui::g_interactive = 0;
    kui::input_capture_changed();  // the present that draws nothing (vk.cpp)
    check(!kui::g_text_input.load(), "no text field has the keyboard once the last window closed");
    pump();
}

// The system arrow: hidden on Windows as a capture starts (Kiln draws its cursor; Windows sends no WM_SETCURSOR while a
// window holds the mouse capture), shown under Wine (it ends XWayland's pointer lock), the window's cursor back after.
void replay_arrow() {
    pump();
    SetCursor(LoadCursorW(nullptr, IDC_ARROW));
    const HCURSOR arrow = GetCursor();
    kui::g_interactive = 1;
    kui::input_capture_changed();
    pump();
    const HCURSOR during = GetCursor();
    if (!under_wine()) {
        send(WM_KILLFOCUS, 0, 0);
        check(GetCursor() == arrow, "Windows: focus loss restores the cursor even while the menu remains open");
        send(WM_SETFOCUS, 0, 0);
        check(GetCursor() == nullptr, "Windows: returning to the captured menu hides the cursor again");
        send(WM_ACTIVATEAPP, FALSE, 0);
        check(GetCursor() == arrow, "Windows: alt-tab restores the cursor without another render frame");
        send(WM_ACTIVATEAPP, TRUE, 0);
        check(GetCursor() == nullptr, "Windows: activation hides the cursor again while capturing");
    }
    kui::g_interactive = 0;
    kui::input_capture_changed();
    pump();
    const HCURSOR after = GetCursor();
    if (under_wine())
        check(during == arrow, "Wine: the system arrow shows as a capture starts (it ends the pointer lock)");
    else
        check(arrow != nullptr && during == nullptr, "Windows: the system arrow is hidden as a capture starts (%p, was %p)",
              static_cast<void*>(during), static_cast<void*>(arrow));
    check(after == arrow, "the window's cursor is back after the capture (%p, was %p)", static_cast<void*>(after),
          static_cast<void*>(arrow));
    if (!under_wine()) {
        const int counter = ShowCursor(TRUE);
        ShowCursor(FALSE);
        kui::g_interactive = 1;
        // WM_SETCURSOR can arrive before the posted capture-start message.
        send(WM_SETCURSOR, reinterpret_cast<WPARAM>(g_win), MAKELPARAM(HTCLIENT, WM_MOUSEMOVE));
        kui::input_capture_changed();
        pump();
        kui::input_cursor_release();  // the production drawing-failure / shutdown / on_unload cleanup, no render frame
        check(GetCursor() == arrow, "Windows: shutdown cleanup restores even when WM_SETCURSOR hid first");
        send(WM_SETCURSOR, reinterpret_cast<WPARAM>(g_win), MAKELPARAM(HTCLIENT, WM_MOUSEMOVE));
        check(GetCursor() == arrow, "Windows: shutdown does not hide the cursor again while capture flags are still set");
        kui::g_interactive = 0;
        kui::input_capture_changed();
        pump();
        kui::g_interactive = 1;
        kui::input_capture_changed();
        pump();
        const HCURSOR hand = LoadCursorW(nullptr, IDC_HAND);
        SetCursor(hand);  // the game changes its own cursor while Kiln has the mouse
        check(GetCursor() == nullptr, "Windows: EXE SetCursor during capture keeps OS cursor hidden");
        send(WM_SETCURSOR, reinterpret_cast<WPARAM>(g_win), MAKELPARAM(HTCAPTION, WM_MOUSEMOVE));
        const HCURSOR nc = GetCursor();
        SetCursor(hand);
        check(GetCursor() == nc && nc != nullptr,
              "Windows: EXE SetCursor during capture does not hide non-client title-bar cursor");
        send(WM_SETCURSOR, reinterpret_cast<WPARAM>(g_win), MAKELPARAM(HTCLIENT, WM_MOUSEMOVE));
        check(GetCursor() == nullptr, "Windows: returning to client hides cursor again");
        kui::g_interactive = 0;
        kui::input_capture_changed();
        pump();
        check(GetCursor() == hand, "Windows: capture off preserves the game's replacement cursor");
        const int after_counter = ShowCursor(TRUE);
        ShowCursor(FALSE);
        check(after_counter == counter, "Windows: capture and cleanup never change the game's ShowCursor counter");
        SetCursor(arrow);
    }
    kui::input_replay();
    imgui_events_taken();
}

// Exercise actual ImGui frames, not just the queued records: trickling and focus clearing happen in NewFrame.
void replay_pointer_frames() {
    auto& io = ImGui::GetIO();
    io.IniFilename = nullptr;
    io.ConfigFlags |= ImGuiConfigFlags_NoMouseCursorChange;
    unsigned char* pixels = nullptr;
    int w = 0, h = 0;
    io.Fonts->GetTexDataAsRGBA32(&pixels, &w, &h);
    io.ClearInputMouse();
    imgui_events_taken();
    kui::g_interactive = 1;
    kui::input_capture_changed();
    auto begin = [&] {
        kui::input_replay();
        kui::input_new_frame(1920, 1080, [] {});
        io.DeltaTime = 1.0f / 60.0f;
        ImGui::NewFrame();
    };
    send(WM_SETFOCUS, 0, 0);
    send(WM_MOUSEMOVE, 0, MAKELPARAM(100, 100));
    begin(); ImGui::EndFrame();
    send(WM_LBUTTONDOWN, MK_LBUTTON, MAKELPARAM(100, 100));
    begin();
    check(ImGui::IsMouseClicked(0) && io.MousePos.x == 100 && io.MousePos.y == 100,
          "frames: an ordinary message press is clickable immediately at the drawn pointer");
    ImGui::EndFrame();
    send(WM_MOUSEMOVE, MK_LBUTTON, MAKELPARAM(130, 140));
    begin();
    check(ImGui::IsMouseDragging(0, 0) && io.MousePos.x == 130 && io.MousePos.y == 140,
          "frames: a held drag follows mouse movement unchanged");
    ImGui::EndFrame();
    send(WM_LBUTTONUP, 0, MAKELPARAM(130, 140));
    begin();
    check(ImGui::IsMouseReleased(0) && !io.MouseDown[0], "frames: the message release ends the drag immediately");
    ImGui::EndFrame();
    send(WM_MOUSEWHEEL, MAKEWPARAM(0, WHEEL_DELTA), 0);
    send(WM_MOUSEHWHEEL, MAKEWPARAM(0, WHEEL_DELTA), 0);
    begin();
    check(io.MouseWheel == 1 && io.MouseWheelH == -1, "frames: vertical and horizontal scrolling are unchanged");
    ImGui::EndFrame();
    send(WM_CHAR, 'x', 0);
    begin();
    check(io.InputQueueCharacters.Size == 1 && io.InputQueueCharacters[0] == 'x', "frames: character input is unchanged");
    ImGui::EndFrame();
    for (bool loss_first : {true, false}) {
        send(WM_SETFOCUS, 0, 0);
        begin(); ImGui::EndFrame();
        if (loss_first) send(WM_KILLFOCUS, 0, 0);
        send(WM_LBUTTONDOWN, MK_LBUTTON, MAKELPARAM(130, 140));
        send(WM_LBUTTONUP, 0, MAKELPARAM(130, 140));
        if (!loss_first) send(WM_KILLFOCUS, 0, 0);
        int presses = 0, releases = 0;
        bool placed = true;
        for (int frame = 0; frame < 5; ++frame) {
            begin();
            if (ImGui::IsMouseClicked(0)) {
                ++presses;
                placed = placed && io.MousePos.x == 130 && io.MousePos.y == 140;
            }
            if (ImGui::IsMouseReleased(0)) ++releases;
            ImGui::EndFrame();
        }
        check(presses == 1 && releases == 1 && placed && !io.MouseDown[0],
              "frames: focus loss %s a click: one placed press and release (%d, %d)",
              loss_first ? "before" : "after", presses, releases);
    }
    send(WM_SETFOCUS, 0, 0);
    begin(); ImGui::EndFrame();
    kui::g_interactive = 0;
    kui::input_capture_changed();
    begin(); ImGui::EndFrame();
}

void replay_screen_opens() {
    fresh();
    ImGui::CreateContext();
    ImGui::GetIO().DisplaySize = ImVec2(1920, 1080);
    check(ImGui_ImplWin32_Init(g_win), "ImGui's Win32 backend on the test window");
    // The first captured click of the session can have its raw record replayed a frame before the first
    // button message. It must use twin matching too, not the old session-wide legacy-message latch.
    kui::g_interactive = 1;
    kui::input_capture_changed();  // discard the earlier tests' mouse messages, before any replay sees them
    post_pump(WM_INPUT, RIM_INPUT, raw_mouse(RI_MOUSE_LEFT_BUTTON_DOWN));
    post_pump(WM_INPUT, RIM_INPUT, raw_mouse(RI_MOUSE_LEFT_BUTTON_UP));
    post_pump(WM_INPUT, RIM_INPUT, raw_mouse(RI_MOUSE_MIDDLE_BUTTON_DOWN));
    post_pump(WM_INPUT, RIM_INPUT, raw_mouse(RI_MOUSE_MIDDLE_BUTTON_UP));
    post_pump(WM_INPUT, RIM_INPUT, raw_mouse(RI_MOUSE_BUTTON_4_DOWN));
    post_pump(WM_INPUT, RIM_INPUT, raw_mouse(RI_MOUSE_BUTTON_4_UP));
    post_pump(WM_INPUT, RIM_INPUT, raw_mouse(RI_MOUSE_BUTTON_5_DOWN));
    post_pump(WM_INPUT, RIM_INPUT, raw_mouse(RI_MOUSE_BUTTON_5_UP));
    kui::input_replay();
    check(imgui_presses(2) == 1, "before any button messages: the raw-only middle button keeps its existing fallback");
    check(imgui_presses(3) == 1 && imgui_presses(4) == 1,
          "before any button messages: raw-only Mouse4 and Mouse5 keep their fallback presses (x1=%d x2=%d)",
          imgui_presses(3), imgui_presses(4));
    const int first_raw = imgui_presses(0);
    post_pump(WM_LBUTTONDOWN, MK_LBUTTON, MAKELPARAM(100, 100));
    post_pump(WM_LBUTTONUP, 0, MAKELPARAM(100, 100));
    kui::input_replay();
    check(first_raw == 0 && imgui_presses(0) == 1,
          "first click, raw a frame before the first message: no early feed, one immediate message press (%d early, %d total)",
          first_raw, imgui_presses(0));
    Sleep(150);
    kui::input_replay();
    check(imgui_presses(0) == 1, "first click: no duplicate after the raw wait");
    imgui_events_taken();
    kui::g_interactive = 0;
    kui::input_capture_changed();
    kui::input_replay();
    imgui_events_taken();

    // play: the game keeps its cursor at the centre for mouse look; an attack click, then a Kiln screen opens before
    // the overlay's next frame (or a hitch kept the frame back)
    send(WM_MOUSEMOVE, 0, MAKELPARAM(960, 540));
    send(WM_LBUTTONDOWN, MK_LBUTTON, MAKELPARAM(960, 540));
    send(WM_LBUTTONUP, 0, MAKELPARAM(960, 540));
    send(WM_LBUTTONDOWN, MK_LBUTTON, MAKELPARAM(960, 540));  // held as the screen opens
    kui::g_interactive = 1;
    kui::input_capture_changed();
    kui::input_replay();
    check(imgui_presses(0) == 0, "a screen that opens gets no click of play that was still queued (%d presses)", imgui_presses(0));
    imgui_events_taken();
    send(WM_LBUTTONUP, 0, MAKELPARAM(960, 540));  // the held button's release: up already, it clicks nothing
    send(WM_MOUSEMOVE, 0, MAKELPARAM(100, 100));
    send(WM_LBUTTONDOWN, MK_LBUTTON, MAKELPARAM(100, 100));
    send(WM_LBUTTONUP, 0, MAKELPARAM(100, 100));
    kui::input_replay();
    check(imgui_presses(0) == 1, "a click on the open screen reaches it (%d presses)", imgui_presses(0));
    imgui_events_taken();

    // a hitch: no frame for 300 ms, the mouse moved; raw records come ahead of the window's coalesced WM_MOUSEMOVE
    Sleep(300);
    send(WM_INPUT, RIM_INPUT, raw_mouse(0, 500, 40));
    send(WM_MOUSEMOVE, 0, MAKELPARAM(120, 100));
    kui::input_replay();
    const std::string hitch = imgui_positions();
    check(hitch == " (120, 100)", "after a hitch the cursor goes where the window says, not by raw deltas first:%s", hitch.c_str());
    imgui_events_taken();

    // Idle pause >250 ms followed by a WM_INPUT packet ahead of WM_MOUSEMOVE: must NOT feed unaccelerated raw counts
    Sleep(300);
    send(WM_INPUT, RIM_INPUT, raw_mouse(0, 30, 0));
    kui::input_replay();
    check(imgui_positions().empty(), "after a >250ms idle pause, a single early WM_INPUT does not move Kiln's cursor:%s",
          imgui_positions().c_str());
    imgui_events_taken();

    // On Windows once WM_MOUSEMOVE has proven alive in this capture, even sustained raw deltas do not replace OS cursor scaling
    if (!under_wine()) {
        Sleep(270);
        send(WM_INPUT, RIM_INPUT, raw_mouse(0, 30, 0));
        kui::input_replay();
        check(imgui_positions().empty(), "Windows: once WM_MOUSEMOVE works, sustained raw deltas do not override it:%s",
              imgui_positions().c_str());
        imgui_events_taken();
    }

    // Fresh capture with NO WM_MOUSEMOVE yet (suppressed legacy / Wine XWayland pointer lock): sustained unanswered
    // raw motion spanning >=250ms and >=16 counts latches raw fallback cleanly until a moving WM_MOUSEMOVE arrives
    kui::g_interactive = 0;
    kui::input_capture_changed();
    kui::g_interactive = 1;
    kui::input_capture_changed();
    kui::input_replay();
    imgui_events_taken();
    kui::input_new_frame(1920, 1080, [] { ImGui::GetIO().AddMousePosEvent(120, 100); });
    imgui_events_taken();
    send(WM_INPUT, RIM_INPUT, raw_mouse(0, 20, 0));
    kui::input_replay();
    check(imgui_positions().empty(), "suppressed-legacy fallback waits for >=250ms of active raw motion");
    imgui_events_taken();
    Sleep(270);
    send(WM_INPUT, RIM_INPUT, raw_mouse(0, 30, 0));
    kui::input_replay();
    const std::string raw_only = imgui_positions();
    check(raw_only == " (150, 100)", "sustained unanswered raw motion moves Kiln's cursor:%s", raw_only.c_str());
    imgui_events_taken();

    replay_pointer_cases();

    kui::g_interactive = 0;
    kui::input_capture_changed();
    kui::input_replay();
    imgui_events_taken();
    // pointer-api begin
    // a capture with no pointer of Kiln's yet: the backend's position is Kiln's from then on, on the swapchain (here a
    // 960x540 client area for a 1920x1080 picture); without a capture it is mapped and kept
    send(WM_SIZE, SIZE_RESTORED, MAKELPARAM(960, 540));
    kui::g_interactive = 1;
    kui::input_capture_changed();
    kui::input_replay();
    imgui_events_taken();
    kui::input_new_frame(1920, 1080, [] { ImGui::GetIO().AddMousePosEvent(100, 50); });
    std::string taken = imgui_positions();
    imgui_events_taken();
    Sleep(300);
    send(WM_INPUT, RIM_INPUT, raw_mouse(0, 10, 0));  // first packet starts raw stall without jumping yet
    kui::input_replay();
    check(imgui_positions().empty(), "after backend pointer, a single packet after pause waits for WM_MOUSEMOVE");
    imgui_events_taken();
    Sleep(270);
    send(WM_INPUT, RIM_INPUT, raw_mouse(0, 20, 0));  // sustained suppressed legacy moves Kiln's pointer from there
    kui::input_replay();
    taken += imgui_positions();
    imgui_events_taken();
    check(taken == " (200, 100) (220, 100)", "a capture's first pointer from the backend, mapped, then Kiln's own:%s", taken.c_str());
    kui::g_interactive = 0;
    kui::input_capture_changed();
    kui::input_replay();
    imgui_events_taken();
    kui::input_new_frame(1920, 1080, [] { ImGui::GetIO().AddMousePosEvent(100, 50); });
    taken = imgui_positions();
    check(taken == " (200, 100)", "no capture: the backend's position, mapped onto the picture:%s", taken.c_str());
    imgui_events_taken();
    send(WM_SIZE, SIZE_RESTORED, MAKELPARAM(1920, 1080));
    // pointer-api end
    replay_arrow();
    replay_typing();
    replay_pointer_frames();
    ImGui_ImplWin32_Shutdown();
    ImGui::DestroyContext();
}

// ---- a key press a mod sends while a Kiln text field has the keyboard (text_keep.h; HadToRegister, 31.13: "t" typed
// "tb" in the Kiln menu's search, as ShroudLink's client add-on taps B when its MODS key T goes down) ----
std::string imgui_text() {
    std::string s;
    for (const ImGuiInputEvent& e : ImGui::GetCurrentContext()->InputEventsQueue)
        if (e.Type == ImGuiInputEventType_Text) s += static_cast<char>(e.Text.Char);
    return s;
}
int imgui_key_downs(ImGuiKey key) {
    int n = 0;
    for (const ImGuiInputEvent& e : ImGui::GetCurrentContext()->InputEventsQueue)
        if (e.Type == ImGuiInputEventType_Key && e.Key.Key == key && e.Key.Down) ++n;
    return n;
}
// What Windows gives the game window for one tap of a letter key: its raw records from a keyboard (or, for a press a
// module sent, from no device), the key messages, the character TranslateMessage made.
void tap(UINT vk, UINT scan, char c, bool keyboard = true) {
    const LPARAM down = raw_key(static_cast<USHORT>(scan), RI_KEY_MAKE, static_cast<USHORT>(vk));
    const LPARAM up = raw_key(static_cast<USHORT>(scan), RI_KEY_BREAK, static_cast<USHORT>(vk));
    if (keyboard) {  // a keyboard's records name their device; SendInput's name none
        g_raw[down - kRawBase].header.hDevice = reinterpret_cast<HANDLE>(0x10041);
        g_raw[up - kRawBase].header.hDevice = reinterpret_cast<HANDLE>(0x10041);
    }
    send(WM_INPUT, RIM_INPUT, down);
    send(WM_KEYDOWN, vk, key_l(scan, false, false));
    send(WM_CHAR, static_cast<WPARAM>(c), key_l(scan, false, false));
    send(WM_INPUT, RIM_INPUT, up);
    send(WM_KEYUP, vk, key_l(scan, false, true));
}
// ShroudLink's press_menu_key (client/src/input.rs): B by its scan code, down and up, in one SendInput call
UINT send_b() {
    INPUT in[2]{};
    for (INPUT& i : in) {
        i.type = INPUT_KEYBOARD;
        i.ki.wScan = 0x30;
        i.ki.dwFlags = KEYEVENTF_SCANCODE;
    }
    in[1].ki.dwFlags |= KEYEVENTF_KEYUP;
    return SendInput(2, in, sizeof(INPUT));
}
// A character typed from the game's process (KEYEVENTF_UNICODE: an on-screen keyboard or a paste), down and up
UINT send_char(wchar_t c) {
    INPUT in[2]{};
    for (INPUT& i : in) {
        i.type = INPUT_KEYBOARD;
        i.ki.wScan = static_cast<WORD>(c);
        i.ki.dwFlags = KEYEVENTF_UNICODE;
    }
    in[1].ki.dwFlags |= KEYEVENTF_KEYUP;
    return SendInput(2, in, sizeof(INPUT));
}
// The presses of `vk` Kiln's own key handling got (g_kiln_keys)
int kiln_downs(uint32_t vk) {
    char want[32];
    std::snprintf(want, sizeof want, "vk=%u ", vk);
    int n = 0;
    for (const auto& x : kui::g_kiln_keys)
        if (x.rfind(want, 0) == 0 && x.find(" down=1 ") != std::string::npos) ++n;
    return n;
}
void mod_sent_key_in_text_field() {
    fresh();
    ImGui::CreateContext();
    ImGui::GetIO().DisplaySize = ImVec2(1920, 1080);
    check(ImGui_ImplWin32_Init(g_win), "text field: ImGui's Win32 backend on the test window");
    kui::input_replay();
    imgui_events_taken();
    kui::g_menu_open = true;  // the Kiln menu, its search field has the keyboard
    kui::g_text_input = true;
    kui::input_capture_changed();
    kui::input_replay();
    imgui_events_taken();

    // the player types "t t"; after each T the add-on taps B from the game's process (here SendInput reaches no window:
    // no desktop; the harness plays what Windows gives the game window for it)
    tap('T', 0x14, 't');
    send_b();
    tap('B', 0x30, 'b', false);
    tap(VK_SPACE, 0x39, ' ');
    tap('T', 0x14, 't');
    send_b();
    tap('B', 0x30, 'b', false);
    kui::input_replay();
    check(imgui_text() == "t t", "text field: a press a mod sends with SendInput types nothing (\"t t\", not \"tb tb\"): \"%s\"",
          imgui_text().c_str());
    check(imgui_key_downs(ImGuiKey_B) == 0, "text field: nor does its key reach the field (%d B downs)", imgui_key_downs(ImGuiKey_B));
    imgui_events_taken();

    // keybd_event, the older call, the same
    keybd_event('B', 0x30, 0, 0);
    keybd_event('B', 0x30, KEYEVENTF_KEYUP, 0);
    tap('B', 0x30, 'b', false);
    kui::input_replay();
    check(imgui_text().empty(), "text field: a press a mod sends with keybd_event types nothing: \"%s\"", imgui_text().c_str());
    imgui_events_taken();

    // the player's own B types, also right after a sent one
    send_b();
    tap('B', 0x30, 'b', false);
    tap('B', 0x30, 'b');
    tap('A', 0x1E, 'a');
    kui::input_replay();
    check(imgui_text() == "ba", "text field: the player's own B right after a sent one types (\"ba\"): \"%s\"", imgui_text().c_str());
    imgui_events_taken();

    // another program's input (an on-screen keyboard: from no device, never sent from the game's process) types
    tap('B', 0x30, 'b', false);
    kui::input_replay();
    check(imgui_text() == "b", "text field: another program's input types: \"%s\"", imgui_text().c_str());
    imgui_events_taken();

    // two Bs in a row, the sent one's and the player's, with both raw records ahead of the key messages (a message pump
    // may take the WM_INPUTs first): one types, and Kiln's key handling gets both
    kui::g_kiln_keys.clear();
    send_b();
    {
        const LPARAM sent_down = raw_key(0x30, RI_KEY_MAKE, 'B'), sent_up = raw_key(0x30, RI_KEY_BREAK, 'B');
        const LPARAM own_down = raw_key(0x30, RI_KEY_MAKE, 'B'), own_up = raw_key(0x30, RI_KEY_BREAK, 'B');
        g_raw[own_down - kRawBase].header.hDevice = reinterpret_cast<HANDLE>(0x10041);
        g_raw[own_up - kRawBase].header.hDevice = reinterpret_cast<HANDLE>(0x10041);
        send(WM_INPUT, RIM_INPUT, sent_down);
        send(WM_INPUT, RIM_INPUT, sent_up);
        send(WM_INPUT, RIM_INPUT, own_down);
        send(WM_KEYDOWN, 'B', key_l(0x30, false, false));
        send(WM_CHAR, 'b', key_l(0x30, false, false));
        send(WM_KEYUP, 'B', key_l(0x30, false, true));
        send(WM_INPUT, RIM_INPUT, own_up);
        send(WM_KEYDOWN, 'B', key_l(0x30, false, false));
        send(WM_CHAR, 'b', key_l(0x30, false, false));
        send(WM_KEYUP, 'B', key_l(0x30, false, true));
    }
    kui::input_replay();
    check(imgui_text() == "b" && imgui_key_downs(ImGuiKey_B) == 1,
          "text field: a sent B and the player's B, their raw records first: one types (\"b\", 1 B down): \"%s\", %d B downs",
          imgui_text().c_str(), imgui_key_downs(ImGuiKey_B));
    check(kiln_downs('B') == 2, "text field: Kiln's key handling gets both B presses (%d):%s", kiln_downs('B'),
          join(kui::g_kiln_keys).c_str());
    imgui_events_taken();

    // a sent B whose key message comes without a raw record although raw keyboard records came before (Proton need not
    // deliver every key as one): kept out all the same, and the player's A and B after it type, in that order
    send_b();
    send(WM_KEYDOWN, 'B', key_l(0x30, false, false));
    send(WM_CHAR, 'b', key_l(0x30, false, false));
    send(WM_KEYUP, 'B', key_l(0x30, false, true));
    tap('A', 0x1E, 'a');
    tap('B', 0x30, 'b');
    kui::input_replay();
    check(imgui_text() == "ab", "text field: a sent B without its raw record types nothing, the player's \"ab\" after it types: \"%s\"",
          imgui_text().c_str());
    imgui_events_taken();

    // a character typed from the game's process (KEYEVENTF_UNICODE: an on-screen keyboard or a paste, text by intent and
    // never a game key) types, with a raw record or without
    send_char(L'x');
    send(WM_INPUT, RIM_INPUT, raw_key(0, RI_KEY_MAKE, VK_PACKET));
    send(WM_KEYDOWN, VK_PACKET, key_l(0, false, false));
    send(WM_CHAR, 'x', key_l(0, false, false));
    send(WM_INPUT, RIM_INPUT, raw_key(0, RI_KEY_BREAK, VK_PACKET));
    send(WM_KEYUP, VK_PACKET, key_l(0, false, true));
    send_char(L'y');
    send(WM_KEYDOWN, VK_PACKET, key_l(0, false, false));
    send(WM_CHAR, 'y', key_l(0, false, false));
    send(WM_KEYUP, VK_PACKET, key_l(0, false, true));
    kui::input_replay();
    check(imgui_text() == "xy", "text field: characters typed from the game's process (KEYEVENTF_UNICODE) type (\"xy\"): \"%s\"",
          imgui_text().c_str());
    imgui_events_taken();

    // no text field has the keyboard: nothing is written down, a sent press is a key like any other
    kui::g_text_input = false;
    send_b();
    kui::g_text_input = true;
    tap('B', 0x30, 'b', false);
    kui::input_replay();
    check(imgui_text() == "b", "text field: a press a mod sent while no field had the keyboard is no sent press: \"%s\"",
          imgui_text().c_str());
    imgui_events_taken();

    kui::g_text_input = false;
    kui::g_menu_open = false;
    kui::input_capture_changed();
    kui::input_replay();
    ImGui_ImplWin32_Shutdown();
    ImGui::DestroyContext();
}

// ---- subscribe_pointer_press (0.2.0-dev.30): left/right presses over the game's UI for the core's slot clicks ----
struct PointerLog {
    std::vector<KilnUiPointerPress> asked;
    uint32_t take_mods = ~0u;  // answer TAKE when the press's modifiers are exactly these
};
uint32_t KILN_CALL pointer_collect(const KilnUiPointerPress* p, void* user) {
    auto* log = static_cast<PointerLog*>(user);
    log->asked.push_back(*p);
    return p->mods == log->take_mods ? KILN_UI_POINTER_TAKE : KILN_UI_POINTER_PASS;
}
uint32_t KILN_CALL pointer_fault(const KilnUiPointerPress*, void*) {
    volatile int* null = nullptr;
    return static_cast<uint32_t>(*null);
}
void pointer_presses() {
    fresh();
    PointerLog log;
    log.take_mods = KILN_UI_MOD_CTRL;
    KilnHandle h = 0;
    check(kui::input_pointer_subscribe(11, &pointer_collect, &log, &h) == KILN_OK && h, "pointer: subscribed");
    hold(true);
    Run r = run([] {
        send(WM_LBUTTONDOWN, MK_LBUTTON | MK_CONTROL, MAKELPARAM(10, 20));
        send(WM_LBUTTONUP, MK_CONTROL, MAKELPARAM(10, 20));
    }, nullptr);
    check(log.asked.size() == 1 && log.asked[0].button == 1 && log.asked[0].mods == KILN_UI_MOD_CTRL &&
              log.asked[0].x == 10 && log.asked[0].y == 20 && log.asked[0].size == sizeof(KilnUiPointerPress),
          "pointer: Ctrl+left as a message: asked once, at the message's point, with Ctrl (%zu asks)", log.asked.size());
    check(!contains(r.game, "0201 ") && contains(r.game, "0202 "),
          "pointer: a taken press is kept from the game, its release reaches it:%s", game_text(r).c_str());
    hold(false);
    log.asked.clear();
    r = run([] {
        send(WM_RBUTTONDOWN, MK_RBUTTON, MAKELPARAM(30, 40));
        send(WM_RBUTTONUP, 0, MAKELPARAM(30, 40));
    }, nullptr);
    check(log.asked.size() == 1 && log.asked[0].button == 3 && log.asked[0].mods == 0 && contains(r.game, "0204 ") &&
              contains(r.game, "0205 "),
          "pointer: a plain right click is asked about (button 3) and passed: the game gets both:%s", game_text(r).c_str());
    // the raw record and its message are one press: never asked twice; both follow one answer
    fresh();
    log.asked.clear();
    hold(true);
    r = run([] {
        send(WM_INPUT, RIM_INPUT, raw_mouse(RI_MOUSE_LEFT_BUTTON_DOWN));
        send(WM_LBUTTONDOWN, MK_LBUTTON | MK_CONTROL, MAKELPARAM(10, 20));
        send(WM_INPUT, RIM_INPUT, raw_mouse(RI_MOUSE_LEFT_BUTTON_UP));
        send(WM_LBUTTONUP, MK_CONTROL, MAKELPARAM(10, 20));
    }, nullptr);
    const bool raw_kept = !contains(r.game, "00ff mouse 1 "), msg_kept = !contains(r.game, "0201 ");
    check(log.asked.size() <= 1 && raw_kept == msg_kept && raw_kept == (log.asked.size() == 1) &&
              contains(r.game, "00ff mouse 2 ") && contains(r.game, "0202 "),
          "pointer: raw record + message of one Ctrl+left: asked %zu time(s) (0 = no cursor position without a display: "
          "passed), both treated alike, releases reach the game:%s", log.asked.size(), game_text(r).c_str());
    // a raw record with motion: only the taken press flag goes (the import hook), motion stays
    if (log.asked.size() == 1) {
        fresh();
        r = run([] {
            send(WM_INPUT, RIM_INPUT, raw_mouse(RI_MOUSE_LEFT_BUTTON_DOWN, 4, -2));
            send(WM_LBUTTONDOWN, MK_LBUTTON | MK_CONTROL, MAKELPARAM(10, 20));
        }, nullptr);
        check(r.game == std::vector<std::string>{"00ff mouse 0 4 -2 0"},
              "pointer: a taken press in a record with motion: the game gets the motion only:%s", game_text(r).c_str());
    }
    hold(false);
    // the Kiln menu captures input: nobody is asked, the press is the menu's
    fresh();
    log.asked.clear();
    kui::g_menu_open = true;
    run([] { send(WM_LBUTTONDOWN, MK_LBUTTON, MAKELPARAM(10, 20)); send(WM_LBUTTONUP, 0, MAKELPARAM(10, 20)); }, nullptr);
    kui::g_menu_open = false;
    check(log.asked.empty(), "pointer: while Kiln captures input nobody is asked (%zu)", log.asked.size());
    // unsubscribed: never asked again
    check(kui::input_pointer_unsubscribe(h) == KILN_OK && kui::input_pointer_unsubscribe(h) == KILN_ERR_NOT_FOUND,
          "pointer: unsubscribed (once)");
    fresh();
    r = run([] { send(WM_LBUTTONDOWN, MK_LBUTTON, MAKELPARAM(10, 20)); }, nullptr);
    check(log.asked.empty() && contains(r.game, "0201 "), "pointer: after unsubscribe nobody is asked, the game gets it");
    // a faulting subscriber is removed; the press reaches the game
    KilnHandle f = 0;
    check(kui::input_pointer_subscribe(12, &pointer_fault, nullptr, &f) == KILN_OK, "pointer: a faulting subscriber");
    fresh();
    r = run([] { send(WM_LBUTTONDOWN, MK_LBUTTON, MAKELPARAM(10, 20)); }, nullptr);
    check(contains(r.game, "0201 ") && kui::input_pointer_unsubscribe(f) == KILN_ERR_NOT_FOUND,
          "pointer: a fault removes the subscriber, the press reaches the game:%s", game_text(r).c_str());
    check(kui::input_pointer_subscribe(13, nullptr, nullptr, &f) == KILN_ERR_INVALID_ARGUMENT, "pointer: no fn -> INVALID_ARGUMENT");
}

// ---- kiln.ui.input (0.2.0-dev.31.13): a press an owner takes is its own until the release ----
struct OwnLog {
    std::vector<std::string> lines;
    std::vector<uint32_t> take;  // codes it takes
    bool all = false;
    KilnHandle handle = 0;
    uint32_t disown_vk = 0;  // gives this press up inside its own call (an overlay that closes on it)
};
uint32_t KILN_CALL own_collect(const KilnUiOwnedInput* in, void* user) {
    auto* log = static_cast<OwnLog*>(user);
    static const char* kinds[] = {"?", "press", "repeat", "release", "end"};
    static const char* ends[] = {"", " focus", " world", " lost"};
    char b[96];
    std::snprintf(b, sizeof b, "%s %x%s%s%s", kinds[in->kind < 5 ? in->kind : 0], in->vk, in->end < 4 ? ends[in->end] : " ?",
                  (in->flags & KILN_UI_OWNED_LEAKED) ? " leaked" : "", in->controller ? (in->controller == 1 ? " @1" : " @?") : "");
    log->lines.push_back(b);
    if (in->size != sizeof(KilnUiOwnedInput)) log->lines.push_back("bad size");
    if (in->kind != KILN_UI_OWNED_PRESS) return KILN_UI_OWN_PASS;
    bool take = log->all;
    for (const uint32_t t : log->take) take = take || t == in->vk;
    if (take && in->vk == log->disown_vk && kui::own_disown(log->handle, in->vk, in->controller) != 1) log->lines.push_back("disown said 0");
    return take ? KILN_UI_OWN_TAKE : KILN_UI_OWN_PASS;
}
uint32_t KILN_CALL own_fault(const KilnUiOwnedInput*, void*) {
    volatile int* null = nullptr;
    return static_cast<uint32_t>(*null);
}
bool has_exact(const std::vector<std::string>& v, const std::string& x) { return std::find(v.begin(), v.end(), x) != v.end(); }
// the game's mouse message lines with this message id: their wParam
std::vector<unsigned long long> wparams(const Run& r, UINT msg) {
    std::vector<unsigned long long> out;
    for (const auto& x : r.game) {
        unsigned id = 0;
        unsigned long long w = 0, l = 0;
        if (std::sscanf(x.c_str(), "%x %llx %llx", &id, &w, &l) == 3 && id == msg) out.push_back(w);
    }
    return out;
}

// a fake kiln.client for the world poll: its generation is the test's
uint32_t g_generation = 1;
uint64_t g_client_steps = 0;
KilnResult KILN_CALL fake_client_state(KilnClientState* out) {
    if (!out || out->size < sizeof(KilnClientState)) return KILN_ERR_INVALID_ARGUMENT;
    *out = KilnClientState{};
    out->size = sizeof *out;
    out->generation = g_generation;
    out->client_steps = g_client_steps;
    return KILN_OK;
}
KilnClientApi g_fake_client{};
bool g_client_missing = false;  // kiln.client not registered yet
const void* KILN_CALL fake_service(KilnStr name, uint32_t) {
    return !g_client_missing && std::string(name.ptr, name.len) == KILN_CLIENT_SERVICE ? &g_fake_client : nullptr;
}
KilnApi g_fake_api{};

// kiln.client registered after kiln.ui.input first asked for it: it is asked again (at most once a second), so a world
// change still ends ownership (review 31.13).
void late_client() {
    g_fake_client.header = {sizeof g_fake_client, KILN_CLIENT_VERSION};
    g_fake_client.state = &fake_client_state;
    g_fake_api.service = &fake_service;
    g_client_missing = true;
    kui::g_api = &g_fake_api;
    OwnLog o;
    o.take = {KILN_UI_VK_PAD_A};
    check(kui::own_subscribe(39, KILN_UI_OWN_PAD, &own_collect, &o, &o.handle) == KILN_OK, "late kiln.client: a pad owner");
    kui::pad_key(0, KILN_UI_VK_PAD_A, true, 0, false);  // asks for kiln.client: not there yet
    kui::pad_key(0, KILN_UI_VK_PAD_A, false, 0, false);
    g_client_missing = false;  // registered now
    Sleep(1100);
    kui::pad_key(0, KILN_UI_VK_PAD_A, true, 0, false);
    kui::own_world_poll();
    g_generation = 2;  // the player left the world
    kui::own_world_poll();
    kui::pad_key(0, KILN_UI_VK_PAD_A, false, 0, false);
    check(o.lines == std::vector<std::string>{"press 20c", "release 20c", "press 20c", "end 20c world"} && !kui::own_claimed(),
          "late kiln.client: found later, a world change ends ownership:%s", join(o.lines).c_str());
    g_generation = 1;
    kui::g_api = nullptr;
    kui::own_unsubscribe(o.handle);
}

void owned_input() {
    fresh();
    PointerLog plog;  // the core's slot clicks (subscribe_pointer_press): a later handler, never asked for an owned press
    plog.take_mods = ~0u;
    KilnHandle ph = 0;
    check(kui::input_pointer_subscribe(21, &pointer_collect, &plog, &ph) == KILN_OK, "own: a pointer subscriber too");
    OwnLog bp;  // Blueprint: owns the right button
    bp.take = {VK_RBUTTON};
    check(kui::own_subscribe(30, 0, &own_collect, &bp, &bp.handle) == KILN_ERR_INVALID_ARGUMENT &&
              kui::own_subscribe(30, 16, &own_collect, &bp, &bp.handle) == KILN_ERR_INVALID_ARGUMENT &&
              kui::own_subscribe(30, KILN_UI_OWN_POINTER, nullptr, &bp, &bp.handle) == KILN_ERR_INVALID_ARGUMENT,
          "own: no source, an unknown source bit or no fn -> INVALID_ARGUMENT");
    check(kui::own_subscribe(30, KILN_UI_OWN_POINTER, &own_collect, &bp, &bp.handle) == KILN_OK && bp.handle,
          "own: Blueprint subscribes for the pointer");
    check(kui::input_table()->header.size == sizeof(KilnUiInputApi) && kui::input_table()->header.version == KILN_UI_INPUT_VERSION &&
              kui::input_table()->subscribe_owned && kui::input_table()->pad_state,
          "own: the kiln.ui.input table is v1, every slot set");

    // Blueprint's gesture as window messages: press, drag with the button held, release
    Run r = run([] {
        send(WM_RBUTTONDOWN, MK_RBUTTON, MAKELPARAM(30, 40));
        send(WM_MOUSEMOVE, MK_RBUTTON | MK_SHIFT, MAKELPARAM(35, 44));
        send(WM_MOUSEMOVE, MK_RBUTTON, MAKELPARAM(40, 48));
        send(WM_RBUTTONUP, 0, MAKELPARAM(40, 48));
        send(WM_MOUSEMOVE, 0, MAKELPARAM(41, 48));
    }, nullptr);
    check(bp.lines == std::vector<std::string>{"press 2", "release 2"},
          "own: Blueprint gets the right press and its release, once each:%s", join(bp.lines).c_str());
    check(!contains(r.game, "0204 ") && !contains(r.game, "0205 "),
          "own: the game gets neither the owned press nor its release:%s", game_text(r).c_str());
    check(wparams(r, WM_MOUSEMOVE) == std::vector<unsigned long long>{MK_SHIFT, 0, 0},
          "own: while Blueprint holds it, MK_RBUTTON leaves the game's WM_MOUSEMOVE (other bits stay):%s", game_text(r).c_str());
    check(plog.asked.empty() && !kui::own_owns(bp.handle, VK_RBUTTON, 0), "own: the pointer subscriber was not asked; nothing owned now");

    // the raw record and the message of each transition, with raw motion in between
    bp.lines.clear();
    fresh();
    r = run([] {
        send(WM_INPUT, RIM_INPUT, raw_mouse(RI_MOUSE_RIGHT_BUTTON_DOWN));
        send(WM_RBUTTONDOWN, MK_RBUTTON, MAKELPARAM(30, 40));
        send(WM_INPUT, RIM_INPUT, raw_mouse(0, 6, -2));
        send(WM_MOUSEMOVE, MK_RBUTTON, MAKELPARAM(36, 38));
        send(WM_INPUT, RIM_INPUT, raw_mouse(RI_MOUSE_RIGHT_BUTTON_UP, 3, 0));  // the release with motion: only the flag goes
        send(WM_RBUTTONUP, 0, MAKELPARAM(39, 38));
    }, nullptr);
    check(bp.lines == std::vector<std::string>{"press 2", "release 2"},
          "own: raw records + messages of one gesture: one press, one release:%s", join(bp.lines).c_str());
    check(r.game == std::vector<std::string>{"00ff mouse 0 6 -2 0", "0200 0 260024", "00ff mouse 0 3 0 0"},
          "own: the game gets the motion only (the release record without its flag, WM_MOUSEMOVE without MK_RBUTTON):%s",
          game_text(r).c_str());

    // a pass changes nothing: the left button is not Blueprint's
    bp.lines.clear();
    plog.asked.clear();
    fresh();
    r = run([] {
        send(WM_LBUTTONDOWN, MK_LBUTTON, MAKELPARAM(10, 20));
        send(WM_LBUTTONUP, 0, MAKELPARAM(10, 20));
    }, nullptr);
    check(bp.lines == std::vector<std::string>{"press 1"} && plog.asked.size() == 1 && contains(r.game, "0201 ") &&
              contains(r.game, "0202 "),
          "own: a press the owner passes goes on to the pointer subscriber and the game, its release too:%s", game_text(r).c_str());

    // focus loss mid-gesture: Blueprint hears it; the release that comes back later is the game's
    bp.lines.clear();
    fresh();
    r = run([] {
        send(WM_RBUTTONDOWN, MK_RBUTTON, MAKELPARAM(30, 40));
        send(WM_KILLFOCUS, 0, 0);
        send(WM_ACTIVATEAPP, FALSE, 0);
        send(WM_SETFOCUS, 0, 0);
        send(WM_MOUSEMOVE, MK_RBUTTON, MAKELPARAM(31, 40));
        send(WM_RBUTTONUP, 0, MAKELPARAM(31, 40));
    }, nullptr);
    check(bp.lines == std::vector<std::string>{"press 2", "end 2 focus"},
          "own: focus loss ends ownership once (End Focus):%s", join(bp.lines).c_str());
    check(!contains(r.game, "0204 ") && contains(r.game, "0205 ") && wparams(r, WM_MOUSEMOVE) == std::vector<unsigned long long>{MK_RBUTTON},
          "own: after the loss the game gets the release and the held bit (it never saw the press: nothing held):%s",
          game_text(r).c_str());

    // unload mid-gesture: no callback, the release reaches nobody, the next press is everyone's
    bp.lines.clear();
    fresh();
    r = run([&] {
        send(WM_RBUTTONDOWN, MK_RBUTTON, MAKELPARAM(30, 40));
        check(kui::own_unsubscribe(bp.handle) == KILN_OK && kui::own_unsubscribe(bp.handle) == KILN_ERR_NOT_FOUND,
              "own: Blueprint unsubscribes mid-gesture (once)");
        send(WM_MOUSEMOVE, MK_RBUTTON, MAKELPARAM(31, 40));
        send(WM_RBUTTONUP, 0, MAKELPARAM(31, 40));
        send(WM_RBUTTONDOWN, MK_RBUTTON, MAKELPARAM(32, 40));
        send(WM_RBUTTONUP, 0, MAKELPARAM(32, 40));
    }, nullptr);
    check(bp.lines == std::vector<std::string>{"press 2"}, "own: no callback after unsubscribe:%s", join(bp.lines).c_str());
    check(r.game == std::vector<std::string>{"0200 0 28001f", "0204 2 280020", "0205 0 280020"},
          "own: the orphan's release and held bit stay the game's secret; the next press reaches the game:%s",
          game_text(r).c_str());

    // a key: raw records and messages, repeats, the release
    OwnLog ov;  // an overlay that owns the B key and the middle button
    ov.take = {'B', VK_MBUTTON};
    check(kui::own_subscribe(31, KILN_UI_OWN_KEYS | KILN_UI_OWN_MOUSE, &own_collect, &ov, &ov.handle) == KILN_OK,
          "own: an overlay subscribes for keys and the mouse");
    fresh();
    r = run([] {
        send(WM_INPUT, RIM_INPUT, raw_key(0x30, RI_KEY_MAKE, 'B'));
        send(WM_KEYDOWN, 'B', key_l(0x30, false, false));
        send(WM_INPUT, RIM_INPUT, raw_key(0x30, RI_KEY_MAKE, 'B'));       // the auto-repeat
        send(WM_KEYDOWN, 'B', key_l(0x30, false, false) | (1 << 30));
        send(WM_INPUT, RIM_INPUT, raw_key(0x30, RI_KEY_BREAK, 'B'));
        send(WM_KEYUP, 'B', key_l(0x30, false, true));
    }, nullptr);
    check(ov.lines == std::vector<std::string>{"press 42", "repeat 42", "release 42"},
          "own: the overlay gets the B press, its repeat and its release:%s", join(ov.lines).c_str());
    check(r.game.empty(), "own: the game gets nothing of the owned key (records, WM_KEYDOWN, WM_KEYUP):%s", game_text(r).c_str());
    check(presses(r, 'B', true) == 1 && presses(r, 'B', true, true) == 0 && presses(r, 'B', false) == 0,
          "own: Kiln's own key handling saw the press only (the menu key comes first), not the repeat or release:%s",
          join(r.kiln).c_str());

    // Alt+F4 always reaches the game: an owned F4's release does too (stuck-press guard), and the owner still hears it
    ov.lines.clear();
    ov.take = {'B', VK_MBUTTON, VK_F4};
    fresh();
    r = run([] {
        send(WM_INPUT, RIM_INPUT, raw_key(0x3e, RI_KEY_MAKE, VK_F4));
        send(WM_SYSKEYDOWN, VK_F4, key_l(0x3e, false, false, true));
        send(WM_INPUT, RIM_INPUT, raw_key(0x3e, RI_KEY_BREAK, VK_F4));
        send(WM_SYSKEYUP, VK_F4, key_l(0x3e, false, true, true));
    }, nullptr);
    check(ov.lines == std::vector<std::string>{"press 73", "release 73 leaked"},
          "own: Alt+F4 owned: the owner hears the press and the release (marked leaked):%s", join(ov.lines).c_str());
    check(contains(r.game, "0104 73") && contains(r.game, "0105 73"),
          "own: the game gets WM_SYSKEYDOWN F4 (Alt+F4 closes the game) and so its release:%s", game_text(r).c_str());

    // the middle button: messages, held bit, release
    ov.lines.clear();
    fresh();
    r = run([] {
        send(WM_INPUT, RIM_INPUT, raw_mouse(RI_MOUSE_MIDDLE_BUTTON_DOWN));
        send(WM_MBUTTONDOWN, MK_MBUTTON, MAKELPARAM(5, 5));
        send(WM_MOUSEMOVE, MK_MBUTTON, MAKELPARAM(6, 5));
        send(WM_INPUT, RIM_INPUT, raw_mouse(RI_MOUSE_MIDDLE_BUTTON_UP));
        send(WM_MBUTTONUP, 0, MAKELPARAM(6, 5));
    }, nullptr);
    check(ov.lines == std::vector<std::string>{"press 4", "release 4"}, "own: the middle button: one press, one release:%s",
          join(ov.lines).c_str());
    check(r.game == std::vector<std::string>{"0200 0 50006"}, "own: the game gets only the motion, without MK_MBUTTON:%s",
          game_text(r).c_str());

    // a pad's B, owned on controller 1 (the XInput hook's callback, pad_key): hidden until the release, which is the owner's
    KeyLog pads;
    KilnHandle pads_h = 0;
    check(kui::keys_subscribe(32, &key_collect, &pads, KILN_UI_KEYS_PAD, &pads_h) == KILN_OK, "own: a pad key subscriber");
    OwnLog pad_owner;
    pad_owner.take = {KILN_UI_VK_PAD_B};
    check(kui::own_subscribe(33, KILN_UI_OWN_PAD, &own_collect, &pad_owner, &pad_owner.handle) == KILN_OK, "own: a pad owner");
    const bool kept_b = kui::pad_key(1, KILN_UI_VK_PAD_B, true, 0, false);
    const bool owns_b = kui::own_owns(pad_owner.handle, KILN_UI_VK_PAD_B, 1) && !kui::own_owns(pad_owner.handle, KILN_UI_VK_PAD_B, 0);
    KilnUiPadState ps{};
    ps.size = sizeof ps;
    const KilnResult pr = kui::input_pad_state(1, &ps);
    const bool kept_up = kui::pad_key(1, KILN_UI_VK_PAD_B, false, 0, false);
    const bool kept_a = kui::pad_key(1, KILN_UI_VK_PAD_A, true, 0, false);
    kui::pad_key(1, KILN_UI_VK_PAD_A, false, 0, false);
    check(kept_b && owns_b && !kept_up && !kept_a, "own: the owned B is kept from the game until its release; A is not owned");
    check(pad_owner.lines == std::vector<std::string>{"press 20d @1", "release 20d @1", "press 20c @1"},
          "own: the pad owner gets B's press and release on controller 1, and is offered A:%s", join(pad_owner.lines).c_str());
    check(pads.lines == std::vector<std::string>{"vk=524 down=1", "vk=524 down=0"},
          "own: the pad key subscriber never sees the owned B, only A:%s", join(pads.lines).c_str());
    check(pr == KILN_ERR_UNAVAILABLE && ps.size == sizeof ps && ps.controller == 1 && !ps.connected && ps.owned == 0x2000 &&
              ps.hidden == 0x2000,
          "own: pad_state without XInput hooked: UNAVAILABLE, but the owned B shows (owned 0x%x hidden 0x%x)", ps.owned, ps.hidden);
    ps.size = 8;
    check(kui::input_pad_state(1, &ps) == KILN_ERR_INVALID_ARGUMENT && kui::input_pad_state(4, nullptr) == KILN_ERR_INVALID_ARGUMENT,
          "own: pad_state: a short record or controller 4 -> INVALID_ARGUMENT");
    kui::keys_unsubscribe(pads_h);

    // a world change (the fake kiln.client's generation): End World; the release still reaches nobody
    g_fake_client.header = {sizeof g_fake_client, KILN_CLIENT_VERSION};
    g_fake_client.state = &fake_client_state;
    g_fake_api.service = &fake_service;
    kui::g_api = &g_fake_api;
    ov.lines.clear();
    fresh();
    r = run([] {
        send(WM_MBUTTONDOWN, MK_MBUTTON, MAKELPARAM(5, 5));
        kui::own_world_poll();
        g_generation = 2;  // the player left the world
        kui::own_world_poll();
        kui::own_world_poll();
        send(WM_MBUTTONUP, 0, MAKELPARAM(5, 5));
    }, nullptr);
    check(ov.lines == std::vector<std::string>{"press 4", "end 4 world"}, "own: a world change ends ownership once:%s",
          join(ov.lines).c_str());
    check(r.game.empty(), "own: the press's release still never reaches the game:%s", game_text(r).c_str());
    // a disown as the overlay closes on its own press
    ov.take = {VK_ESCAPE};
    ov.lines.clear();
    fresh();
    r = run([&] {
        send(WM_INPUT, RIM_INPUT, raw_key(0x01, RI_KEY_MAKE, VK_ESCAPE));
        send(WM_KEYDOWN, VK_ESCAPE, key_l(0x01, false, false));
        check(kui::own_disown(ov.handle, VK_ESCAPE, 0) == 1 && !kui::own_owns(ov.handle, VK_ESCAPE, 0), "own: the overlay disowns its Escape");
        send(WM_INPUT, RIM_INPUT, raw_key(0x01, RI_KEY_BREAK, VK_ESCAPE));
        send(WM_KEYUP, VK_ESCAPE, key_l(0x01, false, true));
    }, nullptr);
    check(ov.lines == std::vector<std::string>{"press 1b"} && r.game.empty(),
          "own: a disowned press's release reaches nobody, not the game:%s", game_text(r).c_str());
    // the same, given up inside the press's own call: taken, and nobody's at once
    ov.take = {'Q'};
    ov.disown_vk = 'Q';
    ov.lines.clear();
    fresh();
    r = run([&] {
        send(WM_INPUT, RIM_INPUT, raw_key(0x10, RI_KEY_MAKE, 'Q'));
        send(WM_KEYDOWN, 'Q', key_l(0x10, false, false));
        check(!kui::own_owns(ov.handle, 'Q', 0), "own: a press disowned in its own call is not owned");
        send(WM_INPUT, RIM_INPUT, raw_key(0x10, RI_KEY_BREAK, 'Q'));
        send(WM_KEYUP, 'Q', key_l(0x10, false, true));
    }, nullptr);
    check(ov.lines == std::vector<std::string>{"press 51"} && r.game.empty(),
          "own: disowned in its own call: kept from the game, its release reaches nobody:%s%s", join(ov.lines).c_str(),
          game_text(r).c_str());
    kui::g_api = nullptr;
    kui::own_unsubscribe(ov.handle);
    kui::own_unsubscribe(pad_owner.handle);

    // a faulting owner is removed: the press goes on to the others
    KilnHandle f = 0;
    check(kui::own_subscribe(34, KILN_UI_OWN_POINTER, &own_fault, nullptr, &f) == KILN_OK, "own: a faulting owner");
    plog.asked.clear();
    fresh();
    r = run([] { send(WM_LBUTTONDOWN, MK_LBUTTON, MAKELPARAM(10, 20)); send(WM_LBUTTONUP, 0, MAKELPARAM(10, 20)); }, nullptr);
    check(contains(r.game, "0201 ") && contains(r.game, "0202 ") && plog.asked.size() == 1 && kui::own_unsubscribe(f) == KILN_ERR_NOT_FOUND,
          "own: a fault removes the owner; the press reaches the pointer subscriber and the game:%s", game_text(r).c_str());
    kui::input_pointer_unsubscribe(ph);
}

// A pad's B turned into Escape while Kiln has the input (input_synth_escape, from the XInput hook): Kiln's own Escape and
// the key subscribers get its press and its release; an owner of Escape is never offered it (its chance was the pad's B
// itself), so no claim on Escape is left behind (review 31.13).
void synthetic_escape() {
    fresh();
    check(!kui::own_claimed(), "synthetic Escape: nothing claimed before");
    KeyLog keys;
    KilnHandle kh = 0;
    check(kui::keys_subscribe(36, &key_collect, &keys, 0, &kh) == KILN_OK, "synthetic Escape: a key subscriber");
    OwnLog esc;
    esc.take = {VK_ESCAPE};
    check(kui::own_subscribe(37, KILN_UI_OWN_KEYS, &own_collect, &esc, &esc.handle) == KILN_OK, "synthetic Escape: an owner of Escape");
    kui::input_synth_escape();
    check(esc.lines.empty() && !kui::own_owns(esc.handle, VK_ESCAPE, 0) && !kui::own_claimed(),
          "synthetic Escape: the owner is not offered it and no claim is left on Escape:%s", join(esc.lines).c_str());
    check(keys.lines == std::vector<std::string>{"vk=27 down=1", "vk=27 down=0"},
          "synthetic Escape: the key subscriber gets its press and its release:%s", join(keys.lines).c_str());
    kui::own_unsubscribe(esc.handle);
    kui::keys_unsubscribe(kh);
}

// A controller's B while Kiln's menu is open (a mod author's report, 0.2.0-dev.32.2: B closed the game's pause menu
// under Kiln's menu, which stayed open over the unpaused game). The game polls XInputGetStateEx, ordinal 100, and takes
// XInputGetState by name only where that is missing (enshrouded.exe 0x140fd481d); Kiln hooked XInputGetState only, so
// the game read the real pad behind Kiln's menu and Kiln never saw B. This exe's xinput1_4.dll is the test's
// (xinput_fake.cpp). While the menu is open, B through either export: the game reads an idle pad and Kiln gets Escape
// (once per press, the fake's XInputGetState going through its own XInputGetStateEx included); after the menu closed
// with B still held, the game still does not see that B go down; the next B, in play, is the game's.
struct XPad {
    DWORD packet;
    WORD buttons;
    BYTE lt, rt;
    SHORT lx, ly, rx, ry;
};
using XPollFn = DWORD(WINAPI*)(DWORD, XPad*);
size_t escapes(size_t from) {
    size_t n = 0;
    for (size_t i = from; i < kui::g_kiln_keys.size(); ++i) n += kui::g_kiln_keys[i].rfind("vk=27 ", 0) == 0 &&
                                                               kui::g_kiln_keys[i].find(" down=1 ") != std::string::npos;
    return n;
}
void pad_back_in_menu() {
    HMODULE m = LoadLibraryW(L"xinput1_4.dll");
    auto set = m ? reinterpret_cast<void(WINAPI*)(WORD)>(GetProcAddress(m, "KilnFakeXInputSet")) : nullptr;
    auto polls = m ? reinterpret_cast<LONG(WINAPI*)()>(GetProcAddress(m, "KilnFakeXInputPolls")) : nullptr;
    check(m && set && polls, "pad: this exe's xinput1_4.dll is the test's (WINEDLLOVERRIDES xinput1_4=n)");
    if (!m || !set || !polls) return;
    kui::input_hook_xinput();  // as after the game's LoadLibrary of XInput (load_hook.h)
    // as the game: ordinal 100 first, XInputGetState by name otherwise
    const auto ex = reinterpret_cast<XPollFn>(GetProcAddress(m, MAKEINTRESOURCEA(100)));
    const auto by_name = reinterpret_cast<XPollFn>(GetProcAddress(m, "XInputGetState"));
    check(ex && by_name && reinterpret_cast<void*>(ex) != reinterpret_cast<void*>(by_name),
          "pad: the fake exports XInputGetStateEx at ordinal 100 and XInputGetState by name");
    if (!ex || !by_name) return;
    auto poll = [](XPollFn fn) {
        XPad p{};
        const DWORD r = fn(0, &p);
        return r == ERROR_SUCCESS ? static_cast<int>(p.buttons) : -1;
    };
    constexpr WORD kB = 0x2000, kA = 0x1000;
    for (XPollFn fn : {ex, by_name}) {
        const char* via = fn == ex ? "ordinal 100" : "XInputGetState";
        kui::g_menu_open = false;
        set(0);
        poll(fn);
        set(kB);
        check(poll(fn) == kB, "pad (%s): in play the game reads B", via);
        set(0);
        poll(fn);
        kui::g_menu_open = true;  // Kiln's menu, opened from the pause menu's Mods entry
        check(poll(fn) == 0, "pad (%s): menu open, nothing held: idle", via);
        const size_t before = kui::g_kiln_keys.size();
        const LONG polls_before = polls();
        set(kB);
        const int b_down = poll(fn);
        check(b_down == 0, "pad (%s): menu open, B goes down: the game reads an idle pad (read 0x%x)", via, b_down);
        check(escapes(before) == 1, "pad (%s): menu open, B goes down: Kiln gets one Escape (%zu)", via, escapes(before));
        check(polls() == polls_before + 1, "pad (%s): one poll of the pad", via);
        check(poll(fn) == 0 && escapes(before) == 1, "pad (%s): B held: still idle to the game, no second Escape", via);
        kui::g_menu_open = false;  // Escape closed Kiln's menu (ui.cpp dispatch_key); the game's pause menu is back
        check(poll(fn) == 0, "pad (%s): menu closed by B, B still held: the game does not see it go down", via);
        set(kB | kA);
        check(poll(fn) == kA, "pad (%s): A pressed after the close is the game's; B stays hidden", via);
        set(0);
        check(poll(fn) == 0 && escapes(before) == 1, "pad (%s): all let go: idle", via);
        set(kB);
        check(poll(fn) == kB && escapes(before) == 1, "pad (%s): the next B, in play, is the game's and no Escape", via);
        set(0);
        poll(fn);
    }
    kui::g_menu_open = false;
}

// The A that chose the pause menu's Mods entry, still held as Kiln's menu opens, chooses nothing in it: ImGui gets no A
// until it is let go and pressed again (input.cpp g_pad_head). In play the game reads the pad as it is, Guide included.
// Runs last: input_replay takes what the overlay's queue holds.
void pad_a_that_opened_menu() {
    HMODULE m = GetModuleHandleW(L"xinput1_4.dll");
    auto set = m ? reinterpret_cast<void(WINAPI*)(WORD)>(GetProcAddress(m, "KilnFakeXInputSet")) : nullptr;
    const auto ex = m ? reinterpret_cast<XPollFn>(GetProcAddress(m, MAKEINTRESOURCEA(100))) : nullptr;
    check(set && ex, "pad A: the test's xinput1_4.dll is still loaded (pad_back_in_menu)");
    if (!set || !ex) return;
    ImGui::CreateContext();
    ImGui::GetIO().DisplaySize = ImVec2(1920, 1080);
    check(ImGui_ImplWin32_Init(g_win), "pad A: ImGui's Win32 backend on the test window");
    kui::input_replay();
    imgui_events_taken();
    auto a_presses = [] {
        int n = 0;
        for (const ImGuiInputEvent& e : ImGui::GetCurrentContext()->InputEventsQueue)
            n += e.Type == ImGuiInputEventType_Key && e.Key.Key == ImGuiKey_GamepadFaceDown && e.Key.Down;
        return n;
    };
    auto poll = [&] {
        XPad p{};
        return ex(0, &p) == ERROR_SUCCESS ? static_cast<int>(p.buttons) : -1;
    };
    constexpr WORD kA = 0x1000, kGuide = 0x0400;
    kui::g_menu_open = false;
    set(0);
    poll();
    set(kA | kGuide);
    const int play = poll();
    check(play == (kA | kGuide), "pad A: in play the game reads A and Guide as they are (read 0x%x)", play);
    set(kA);
    poll();
    kui::g_menu_open = true;  // the Mods entry opened Kiln's menu; A is still held
    check(poll() == 0, "pad A: menu open, A still held: the game reads an idle pad");
    kui::input_replay();
    check(a_presses() == 0, "pad A: the A that opened Kiln's menu chooses nothing in it (%d presses)", a_presses());
    imgui_events_taken();
    set(0);
    poll();
    kui::input_replay();
    set(kA);
    poll();
    kui::input_replay();
    check(a_presses() == 1, "pad A: let go and pressed again in the menu, it is Kiln's (%d presses)", a_presses());
    imgui_events_taken();
    set(0);
    poll();
    kui::g_menu_open = false;
    kui::input_replay();
    ImGui_ImplWin32_Shutdown();
    ImGui::DestroyContext();
}

// B's synthetic Escape is a key-subscriber notification, NOT an ImGui key event. Even when a poll lands after replay,
// the shell sees one Back, from GamepadFaceRight on the next replay, never a delayed synthetic Escape (kiln#182).
void pad_b_one_imgui_back() {
    HMODULE m = GetModuleHandleW(L"xinput1_4.dll");
    auto set = m ? reinterpret_cast<void(WINAPI*)(WORD)>(GetProcAddress(m, "KilnFakeXInputSet")) : nullptr;
    const auto ex = m ? reinterpret_cast<XPollFn>(GetProcAddress(m, MAKEINTRESOURCEA(100))) : nullptr;
    check(set && ex, "pad B: the test's xinput1_4.dll is still loaded");
    if (!set || !ex) return;
    ImGui::CreateContext();
    auto& io = ImGui::GetIO();
    io.IniFilename = nullptr;
    io.DisplaySize = ImVec2(1920, 1080);
    io.ConfigFlags |= ImGuiConfigFlags_NavEnableKeyboard | ImGuiConfigFlags_NavEnableGamepad;
    check(ImGui_ImplWin32_Init(g_win), "pad B: ImGui's Win32 backend on the message-only window");
    unsigned char* pixels = nullptr;
    int w = 0, h = 0;
    io.Fonts->AddFontDefault();
    io.Fonts->GetTexDataAsRGBA32(&pixels, &w, &h);
    kui::input_replay();
    io.ClearInputKeys();
    auto poll = [&] { XPad p{}; return ex(0, &p); };
    auto frame = [&] {
        ImGui_ImplWin32_NewFrame();
        io.DisplaySize = ImVec2(1920, 1080);
        ImGui::NewFrame();
        const bool back = ImGui::IsKeyPressed(ImGuiKey_Escape, false) || ImGui::IsKeyPressed(ImGuiKey_GamepadFaceRight, false);
        ImGui::EndFrame();
        return back ? 1 : 0;
    };
    kui::g_menu_open = true;
    set(0);
    poll();
    kui::input_replay();
    frame();
    for (bool late : {false, true}) {
        const size_t before = kui::g_kiln_keys.size();
        int backs = 0;
        if (late) kui::input_replay();  // the polling thread runs just AFTER the render thread latched the pad
        set(0x2000);
        poll();
        check(escapes(before) == 1, "pad B (late=%d): exactly one synthetic Escape notification", late);
        if (!late) kui::input_replay();
        backs += frame();
        for (int i = 0; i < 8; ++i) {
            poll();  // held through several polls/frames: no extra Back
            kui::input_replay();
            backs += frame();
            check(!ImGui::IsKeyDown(ImGuiKey_Escape), "pad B (late=%d): synthetic Escape never enters ImGui", late);
        }
        set(0);
        poll();
        kui::input_replay();
        backs += frame();
        check(backs == 1 && escapes(before) == 1, "pad B (late=%d): one physical press gives one ImGui Back (%d)", late, backs);
    }
    kui::g_menu_open = false;
    ImGui_ImplWin32_Shutdown();
    ImGui::DestroyContext();
}

// Wine's own xinput1_3 (not overridden here; Proton's is the same code): it exports XInputGetStateEx at ordinal 100 as
// Windows' does, Kiln finds and hooks both exports in it after the load, and both still answer through the hooks (no
// controller 3 here). The stand-in above proves the rules; this proves the real library's exports and prologues.
void pad_wine_builtin_xinput() {
    HMODULE m = LoadLibraryW(L"xinput1_3.dll");
    const auto ex = m ? reinterpret_cast<XPollFn>(GetProcAddress(m, MAKEINTRESOURCEA(100))) : nullptr;
    const auto by_name = m ? reinterpret_cast<XPollFn>(GetProcAddress(m, "XInputGetState")) : nullptr;
    check(ex && by_name && reinterpret_cast<void*>(ex) != reinterpret_cast<void*>(by_name),
          "pad (Wine's xinput1_3): XInputGetStateEx at ordinal 100 and XInputGetState by name");
    if (!ex || !by_name) return;
    kui::input_hook_xinput();  // as after the game's LoadLibrary of XInput (load_hook.h)
    auto hooked = [](XPollFn fn) {  // safetyhook's jump at the entry: E9 rel32, or FF 25 (an absolute jump)
        const auto* b = reinterpret_cast<const unsigned char*>(fn);
        return b[0] == 0xE9 || (b[0] == 0xFF && b[1] == 0x25);
    };
    check(hooked(ex) && hooked(by_name), "pad (Wine's xinput1_3): both exports hooked");
    XPad p{};
    const DWORD r_ex = ex(3, &p), r_name = by_name(3, &p);
    check(r_ex == ERROR_DEVICE_NOT_CONNECTED && r_name == ERROR_DEVICE_NOT_CONNECTED,
          "pad (Wine's xinput1_3): both answer through the hooks (controller 3 not connected: %lu, %lu)", r_ex, r_name);
}

// greeneye-pad-freeze (ewabsgm 12-10, Kiln 32.35: a Steam Controller 2 through Steam Input froze on the main menu with
// Greeneye mods that Kiln hosts; Greeneye's own dbgcore.dll loader worked). A Greeneye mod loads xinput1_4 itself in
// Kiln's on_ready (The Worst Map Mod, Radiance: LoadLibraryW, then host->hook on XInputGetState and ordinal 100), before
// the game has a window. Kiln's hook used to go in right after that load, and the mod's hook then chained onto Kiln's jump
// (kiln-greeneye hot.cpp: jumppatch Rel32), so Kiln's sat under the mod and the mod's own pad reads went through it. In
// both set-ups that worked, Kiln's hook is the outermost (Greeneye's own loader hooks at the exe's entry point, before
// Kiln's start; Kiln alone hooks after the game's own load). Run in a fresh process ("pad-order"), as during Kiln's start:
// the mod's load (the load hook runs after it), the mod's hook (as kiln-greeneye makes it: onto a jump already there, else
// its own), then the game's start (its first swapchain). Kiln's hook must then be over the mod's: with Kiln's menu open the
// game reads an idle pad while the mod, under Kiln, reads it as it is, and a mod's own read is not a poll of the game's to
// Kiln (its B is no Escape). A library the game loads after its start is hooked at that load, as before.
XPollFn g_mod_next = nullptr;      // what the mod's hook calls on (its trampoline, or the jump's previous destination)
volatile int g_mod_saw = -1;       // the buttons the mod's hook read from below it
DWORD WINAPI mod_xinput(DWORD user, XPad* st) {
    const DWORD r = g_mod_next(user, st);
    if (r == ERROR_SUCCESS && st && user == 0) g_mod_saw = st->buttons;
    return r;
}
void pad_hook_order() {
    // 1. a Greeneye mod's LoadLibraryW during Kiln's start; Kiln's load hook runs after it (ui.cpp after_library_load)
    HMODULE m = LoadLibraryW(L"xinput1_4.dll");
    auto set = m ? reinterpret_cast<void(WINAPI*)(WORD)>(GetProcAddress(m, "KilnFakeXInputSet")) : nullptr;
    auto* ex = m ? reinterpret_cast<uint8_t*>(GetProcAddress(m, MAKEINTRESOURCEA(100))) : nullptr;
    check(m && set && ex, "pad order: this exe's xinput1_4.dll is the test's (WINEDLLOVERRIDES xinput1_4=n)");
    if (!m || !set || !ex) return;
    kui::input_xinput_after_load();
    check(jumppatch::KindOf(ex) == jumppatch::None,
          "pad order: during Kiln's start (before the game's first swapchain) the load hook leaves XInput alone (entry byte 0x%02x)", ex[0]);
    // with the overlay's drawing off (KILN_UI_OVERLAY=0, the overlay guard) Kiln makes no XInput hook at the game's start
    // either (after_library_load makes none with it off): the game's first UI screen leaves XInput alone and arms nothing
    kui::g_overlay_mode = kui::OverlayMode::drawing_off;
    kui::input_xinput_game_ready("test: the first UI screen, drawing off");
    kui::g_overlay_mode = kui::OverlayMode::on;
    check(jumppatch::KindOf(ex) == jumppatch::None,
          "pad order: drawing off: the game's start makes no XInput hook (entry byte 0x%02x)", ex[0]);
    // 2. the mod's hook, as kiln-greeneye makes it at a place outside the exe: onto the jump found there (Rel32: a stub
    //    near it; the jump's old destination is the mod's "next"), else a hook of its own
    static SafetyHookInline own;
    if (jumppatch::KindOf(ex) != jumppatch::None) {
        g_mod_next = reinterpret_cast<XPollFn>(jumppatch::Chain(ex, reinterpret_cast<void*>(&mod_xinput)));
    } else {
        own = safetyhook::create_inline(ex, reinterpret_cast<void*>(&mod_xinput));
        g_mod_next = own ? own.original<XPollFn>() : nullptr;
    }
    check(g_mod_next != nullptr, "pad order: the mod's hook of ordinal 100 is made");
    if (!g_mod_next) return;
    // 3. the game's start: Kiln hooks what is loaded, over the mod's hook
    kui::input_xinput_game_ready("test: the game's first swapchain");
    check(jumppatch::KindOf(ex) != jumppatch::None, "pad order: after the game's start Kiln's hook is at the entry");
    const auto game = reinterpret_cast<XPollFn>(ex);  // the game polls through the entry
    auto poll = [](XPollFn fn) {
        XPad p{};
        return fn(0, &p) == ERROR_SUCCESS ? static_cast<int>(p.buttons) : -1;
    };
    constexpr WORD kA = 0x1000, kB = 0x2000;
    kui::g_menu_open = false;
    set(kA);
    g_mod_saw = -1;
    const int play_read = poll(game), play_mod = g_mod_saw;
    check(play_read == kA && play_mod == kA, "pad order: in play the game and the mod both read A (game 0x%x, mod 0x%x)",
          play_read, play_mod);
    set(0);
    poll(game);
    kui::g_menu_open = true;  // Kiln has the input
    set(kA);
    g_mod_saw = -1;
    const int game_read = poll(game);
    const int mod_read = g_mod_saw;
    check(game_read == 0, "pad order: menu open: the game reads an idle pad (read 0x%x)", game_read);
    check(mod_read == kA,
          "pad order: menu open: the mod's hook, made during Kiln's start, lies under Kiln's and reads the pad as it is "
          "(read 0x%x, idle 0 means Kiln's hook is under the mod's)", mod_read);
    set(0);
    poll(game);
    set(kB);
    size_t before = kui::g_kiln_keys.size();
    XPad own_read{};
    const DWORD r = g_mod_next(0, &own_read);  // the mod's own read (Radiance's and The Worst Map Mod's PadReadFn)
    const size_t own_escapes = escapes(before);
    check(r == ERROR_SUCCESS && own_read.buttons == kB && own_escapes == 0,
          "pad order: a mod's own read of B is not a poll of the game's: it reads B, Kiln makes no Escape of it (buttons 0x%x, "
          "Escapes %zu)", own_read.buttons, own_escapes);
    before = kui::g_kiln_keys.size();
    const int b_read = poll(game);
    const size_t b_escapes = escapes(before);
    check(b_read == 0 && b_escapes == 1, "pad order: the game's poll of the same B: idle to the game, one Escape (read 0x%x, %zu)",
          b_read, b_escapes);
    set(0);
    poll(game);
    kui::g_menu_open = false;
    // 4. after the game's start, a library loaded where no load hook saw it (vulkan-1.dll loaded before kiln.ui and no
    //    DLSS setting: no LoadLibraryExW hook) is hooked at the game's next swapchain or screen change
    HMODULE m13 = LoadLibraryW(L"xinput1_3.dll");  // Wine's builtin (not overridden)
    const auto* ex13 = m13 ? reinterpret_cast<const uint8_t*>(GetProcAddress(m13, MAKEINTRESOURCEA(100))) : nullptr;
    const auto* name13 = m13 ? reinterpret_cast<const uint8_t*>(GetProcAddress(m13, "XInputGetState")) : nullptr;
    check(ex13 && name13 && jumppatch::KindOf(ex13) == jumppatch::None && jumppatch::KindOf(name13) == jumppatch::None,
          "pad order: Wine's xinput1_3 loads unhooked");
    if (!ex13 || !name13) return;
    kui::input_xinput_game_ready("test: a later screen");
    check(jumppatch::KindOf(ex13) != jumppatch::None && jumppatch::KindOf(name13) != jumppatch::None,
          "pad order: a library no load hooked is hooked at the game's next screen (entry bytes 0x%02x, 0x%02x)", ex13[0], name13[0]);
    // the hook over the mod's stays the one made at the start: a later look never hooks an export twice
    const uint8_t entry_now = ex[0];
    kui::input_xinput_game_ready("test: another screen");
    XPad again{};
    set(kA);
    g_mod_saw = -1;
    const DWORD ra = reinterpret_cast<XPollFn>(ex)(0, &again);
    check(ex[0] == entry_now && ra == ERROR_SUCCESS && again.buttons == kA && g_mod_saw == kA,
          "pad order: a later screen leaves the hooks as they are (game 0x%x, mod 0x%x)", again.buttons, g_mod_saw);
    set(0);
    // 5. after the game's start, a library loaded later (the game's own load of XInput) is hooked at that load
    HMODULE m9 = LoadLibraryW(L"xinput9_1_0.dll");  // Wine's builtin (not overridden)
    const auto* name9 = m9 ? reinterpret_cast<const uint8_t*>(GetProcAddress(m9, "XInputGetState")) : nullptr;
    check(name9 && name9 != name13 && jumppatch::KindOf(name9) == jumppatch::None,
          "pad order: Wine's xinput9_1_0 loads unhooked, its own XInputGetState (not xinput1_3's)");
    if (!name9 || name9 == name13) return;
    kui::input_xinput_after_load();
    check(jumppatch::KindOf(name9) != jumppatch::None, "pad order: after the game's start the load hook hooks a library at its load");
}

// With raw keyboard input seen, a key whose first raw record never came (Proton): its WM_KEYDOWN reaches the game, then the
// raw record of its auto-repeat is a new press to Kiln, which an owner takes. The game saw the key go down, so it must get
// the WM_KEYUP too (the stuck-press guard: the claim is leaked), and the owner hears the release marked leaked (review 31.13).
size_t game_key_lines(const Run& r, UINT msg, uint32_t vk) {
    char want[16];
    std::snprintf(want, sizeof want, "%04x %x ", msg, vk);
    size_t n = 0;
    for (const auto& x : r.game) n += x.rfind(want, 0) == 0;
    return n;
}
void owned_key_game_saw() {
    fresh();
    OwnLog ow;
    ow.take = {'K'};
    check(kui::own_subscribe(38, KILN_UI_OWN_KEYS, &own_collect, &ow, &ow.handle) == KILN_OK, "own (game saw it): an owner of K");
    const Run r = run([] {
        send(WM_INPUT, RIM_INPUT, raw_key(0x1e, RI_KEY_MAKE, 'A'));  // raw keyboard input is seen
        send(WM_KEYDOWN, 'A', key_l(0x1e, false, false));
        send(WM_INPUT, RIM_INPUT, raw_key(0x1e, RI_KEY_BREAK, 'A'));
        send(WM_KEYUP, 'A', key_l(0x1e, false, true));
        send(WM_KEYDOWN, 'K', key_l(0x25, false, false));             // K's first raw record never came
        send(WM_INPUT, RIM_INPUT, raw_key(0x25, RI_KEY_MAKE, 'K'));  // the auto-repeat's: a new press to Kiln
        send(WM_KEYDOWN, 'K', repeat_l(0x25));
        send(WM_INPUT, RIM_INPUT, raw_key(0x25, RI_KEY_BREAK, 'K'));
        send(WM_KEYUP, 'K', key_l(0x25, false, true));
    }, nullptr);
    const size_t downs = game_key_lines(r, WM_KEYDOWN, 'K'), ups = game_key_lines(r, WM_KEYUP, 'K');
    check(downs >= 1 && ups == 1, "own (game saw it): the game gets a WM_KEYUP for the WM_KEYDOWN it got (%zu down, %zu up):%s",
          downs, ups, game_text(r).c_str());
    check(game_key_lines(r, WM_KEYDOWN, 'A') == 1 && game_key_lines(r, WM_KEYUP, 'A') == 1, "own (game saw it): A is the game's");
    check(ow.lines == std::vector<std::string>{"press 41", "press 4b", "release 4b leaked"} && !kui::own_claimed(),
          "own (game saw it): the owner hears the press and the release, marked leaked; nothing claimed after:%s",
          join(ow.lines).c_str());
    kui::own_unsubscribe(ow.handle);
}

// Before the GetRawInputData hook: an owned press in a raw record with motion reaches the game whole, so its release must
// too (the stuck-press guard), although the owner keeps hearing it.
void owned_input_without_hook() {
    fresh();
    OwnLog bp;
    bp.take = {VK_RBUTTON};
    check(kui::own_subscribe(35, KILN_UI_OWN_POINTER, &own_collect, &bp, &bp.handle) == KILN_OK, "own (no hook): Blueprint subscribes");
    const Run r = run([] {
        send(WM_INPUT, RIM_INPUT, raw_mouse(RI_MOUSE_RIGHT_BUTTON_DOWN, 4, 0));
        send(WM_RBUTTONDOWN, MK_RBUTTON, MAKELPARAM(30, 40));
        send(WM_MOUSEMOVE, MK_RBUTTON, MAKELPARAM(34, 40));
        send(WM_INPUT, RIM_INPUT, raw_mouse(RI_MOUSE_RIGHT_BUTTON_UP));
        send(WM_RBUTTONUP, 0, MAKELPARAM(34, 40));
    }, nullptr);
    const bool asked = !bp.lines.empty();  // raw-led: the cursor position is asked of the system (none without a display)
    check(asked && bp.lines.back() == "release 2 leaked",
          "own (no hook): the owner hears the release, marked leaked:%s", join(bp.lines).c_str());
    check(contains(r.game, "00ff mouse 4 4 ") && contains(r.game, "00ff mouse 8 ") && contains(r.game, "0205 ") &&
              wparams(r, WM_MOUSEMOVE) == std::vector<unsigned long long>{MK_RBUTTON},
          "own (no hook): the game saw the press (whole record), so it gets the held bit and the release:%s", game_text(r).c_str());
    kui::own_unsubscribe(bp.handle);
}

// bugs-1206: a revoked owner's subscriptions go with it at once (owner_retire.cpp: kiln.hooks' owner-retiring observer,
// on the revoking thread, never waiting), its later ones are refused, and another owner's stay.
void owner_retirement() {
    fresh();
    constexpr KilnOwner dead = 901, live = 902;
    Got feed_dead, feed_live;
    KeyLog keys_dead, keys_live;
    PointerLog ptr_dead, ptr_live;  // never take (no press has these modifiers)
    ptr_dead.take_mods = ptr_live.take_mods = 0x8000;
    OwnLog own_dead;
    own_dead.take = {'B'};
    KilnHandle fd = 0, fl = 0, kd = 0, kl = 0, pd = 0, pl = 0;
    check(kui::input_feed_subscribe(dead, &collect, &feed_dead, &fd) == KILN_OK &&
              kui::input_feed_subscribe(live, &collect, &feed_live, &fl) == KILN_OK &&
              kui::keys_subscribe(dead, &key_collect, &keys_dead, KILN_UI_KEYS_MOUSE, &kd) == KILN_OK &&
              kui::keys_subscribe(live, &key_collect, &keys_live, KILN_UI_KEYS_MOUSE, &kl) == KILN_OK &&
              kui::input_pointer_subscribe(dead, &pointer_collect, &ptr_dead, &pd) == KILN_OK &&
              kui::input_pointer_subscribe(live, &pointer_collect, &ptr_live, &pl) == KILN_OK &&
              kui::own_subscribe(dead, KILN_UI_OWN_KEYS, &own_collect, &own_dead, &own_dead.handle) == KILN_OK,
          "retire: two owners subscribe to window input, keys and pointer presses; one owns B");
    const auto play = [] {
        send(WM_INPUT, RIM_INPUT, raw_key(0x30, RI_KEY_MAKE, 'B'));
        send(WM_KEYDOWN, 'B', key_l(0x30, false, false));
        send(WM_INPUT, RIM_INPUT, raw_key(0x30, RI_KEY_BREAK, 'B'));
        send(WM_KEYUP, 'B', key_l(0x30, false, true));
        send(WM_INPUT, RIM_INPUT, raw_key(0x22, RI_KEY_MAKE, 'G'));  // nobody owns G: the key subscribers get it
        send(WM_KEYDOWN, 'G', key_l(0x22, false, false));
        send(WM_INPUT, RIM_INPUT, raw_key(0x22, RI_KEY_BREAK, 'G'));
        send(WM_KEYUP, 'G', key_l(0x22, false, true));
        send(WM_RBUTTONDOWN, MK_RBUTTON, MAKELPARAM(30, 40));
        send(WM_RBUTTONUP, 0, MAKELPARAM(30, 40));
    };
    Run r = run(play, nullptr);
    check(!feed_dead.lines.empty() && !keys_dead.lines.empty() && !ptr_dead.asked.empty() && !own_dead.lines.empty() &&
              game_key_lines(r, WM_KEYDOWN, 'B') == 0,
          "retire: before the revoke the owner gets all of them, and owns B (%zu/%zu/%zu/%zu)", feed_dead.lines.size(),
          keys_dead.lines.size(), ptr_dead.asked.size(), own_dead.lines.size());
    feed_dead.lines.clear(), feed_live.lines.clear(), keys_dead.lines.clear(), keys_live.lines.clear();
    ptr_dead.asked.clear(), ptr_live.asked.clear(), own_dead.lines.clear();

    kui::g_retired.clear();
    kui::owner_retiring(dead, nullptr);  // as kiln.hooks calls it when the core revokes the owner
    check(kui::g_retired == std::vector<std::string>{"frame 901", "game 901", "render 901", "wheel 901", "native_pass 901", "sessions 901", "outline 901"},
          "retire: the observer also drops its frame callbacks, game-UI subscriptions and menu entries, render-frame "
          "demand, wheel and outlines:%s", join(kui::g_retired).c_str());
    r = run(play, nullptr);
    check(feed_dead.lines.empty() && keys_dead.lines.empty() && ptr_dead.asked.empty() && own_dead.lines.empty(),
          "retire: after the revoke nothing reaches the revoked owner (%zu/%zu/%zu/%zu)", feed_dead.lines.size(),
          keys_dead.lines.size(), ptr_dead.asked.size(), own_dead.lines.size());
    check(game_key_lines(r, WM_KEYDOWN, 'B') == 1 && !feed_live.lines.empty() && !keys_live.lines.empty() && !ptr_live.asked.empty(),
          "retire: B is nobody's (the game gets it); the other owner still gets everything:%s", game_text(r).c_str());
    KilnHandle again[4] = {};
    OwnLog other;
    check(kui::input_feed_subscribe(dead, &collect, &feed_dead, &again[0]) == KILN_ERR_REVOKED &&
              kui::keys_subscribe(dead, &key_collect, &keys_dead, 0, &again[1]) == KILN_ERR_REVOKED &&
              kui::input_pointer_subscribe(dead, &pointer_collect, &ptr_dead, &again[2]) == KILN_ERR_REVOKED &&
              kui::own_subscribe(dead, KILN_UI_OWN_KEYS, &own_collect, &other, &again[3]) == KILN_ERR_REVOKED &&
              !again[0] && !again[1] && !again[2] && !again[3],
          "retire: what the revoked owner asks for afterwards is refused (KILN_ERR_REVOKED)");
    // (without the observer these succeed: never leave them pointing at this frame's logs)
    if (again[0]) kui::input_feed_unsubscribe(again[0]);
    if (again[1]) kui::keys_unsubscribe(again[1]);
    if (again[2]) kui::input_pointer_unsubscribe(again[2]);
    if (again[3]) kui::own_unsubscribe(again[3]);
    check(kui::input_feed_unsubscribe(fd) == KILN_ERR_NOT_FOUND && kui::keys_unsubscribe(kd) == KILN_ERR_NOT_FOUND &&
              kui::input_pointer_unsubscribe(pd) == KILN_ERR_NOT_FOUND && kui::own_unsubscribe(own_dead.handle) == KILN_ERR_NOT_FOUND,
          "retire: its handles are gone (a late unsubscribe: not found)");
    kui::g_retired.clear();
    kui::owner_retiring(dead, nullptr);
    kui::owner_retiring(0, nullptr);
    check(kui::g_retired.empty(), "retire: told again, or owner 0: nothing more");
    check(kui::input_feed_unsubscribe(fl) == KILN_OK && kui::keys_unsubscribe(kl) == KILN_OK &&
              kui::input_pointer_unsubscribe(pl) == KILN_OK,
          "retire: the other owner unsubscribes as usual");
}

// kiln#251: controller rumble (rumble.cpp, kiln_ui_input.h rumble_play ..) against the test's xinput1_4.dll, in a fresh
// process ("pad-rumble"): Kiln calls XInputSetState of the library the game polls, at its entry (a hook there, as Steam
// Input's, gets the call), only when the motors change; effects end, fade and mix; an owner's go when it is revoked; the
// active controller is the one the player last moved; every motor stops at Kiln's exit.
using FakeRumbleFn = LONG(WINAPI*)(DWORD, WORD*, WORD*);
FakeRumbleFn g_fake_rumble = nullptr;
struct Motors2 {
    LONG sets;
    WORD left, right;
};
Motors2 fake_motors(DWORD user) {
    Motors2 m{};
    m.sets = g_fake_rumble(user, &m.left, &m.right);
    return m;
}
using XSetFn = DWORD(WINAPI*)(DWORD, void*);
XSetFn g_steam_next = nullptr;
volatile LONG g_steam_saw = 0;
HANDLE g_steam_gate = nullptr;  // set: the Steam-like hook waits for it (a slow device write)
DWORD WINAPI steam_set_state(DWORD user, void* v) {  // a hook at XInputSetState's entry, as Steam Input's overlay makes one
    InterlockedIncrement(&g_steam_saw);
    if (HANDLE g = g_steam_gate) WaitForSingleObject(g, 5000);
    return g_steam_next(user, v);
}
// the filter that was there before Kiln's crash stop (it hands the crash on to it)
volatile LONG g_prev_filter_calls = 0;
LONG WINAPI test_prev_filter(EXCEPTION_POINTERS*) {
    InterlockedIncrement(&g_prev_filter_calls);
    return 0x5A;
}
// the writes handed to the thread pool are done (rumble.cpp: no caller waits for XInputSetState)
void flushed() { kui::rumble_flush(); }
bool wait_for(DWORD user, WORD left, DWORD ms) {
    const uint64_t until = GetTickCount64() + ms;
    while (GetTickCount64() < until) {
        if (fake_motors(user).left == left) return true;
        Sleep(5);
    }
    return fake_motors(user).left == left;
}
void pad_rumble() {
    SetUnhandledExceptionFilter(&test_prev_filter);  // the game's own crash handling, before any rumble
    const KilnUiInputApi* t = kui::input_table();
    check(t && t->header.size == sizeof(KilnUiInputApi) && t->header.size >= offsetof(KilnUiInputApi, game_rumble) + sizeof(void*) &&
              t->rumble_play && t->rumble_stop && t->rumble_stop_owner && t->rumble_state && t->set_game_rumble && t->game_rumble,
          "rumble: kiln.ui.input has the rumble slots (size %u)", t ? t->header.size : 0u);
    if (!t || !t->rumble_play) return;
    KilnUiRumble r{};
    r.size = sizeof r;
    r.low = 1.f;
    r.high = 1.f;
    KilnHandle h = 0;
    // no XInput library yet: unavailable
    check(t->rumble_play(11, &r, &h) == KILN_ERR_UNAVAILABLE && h == 0, "rumble: no XInput loaded: UNAVAILABLE");
    KilnUiRumbleState st{};
    st.size = sizeof st;
    check(t->rumble_state(0, &st) == KILN_ERR_UNAVAILABLE && st.last_result == 0xFFFFFFFFu, "rumble: state without XInput");
    HMODULE m = LoadLibraryW(L"xinput1_4.dll");
    g_fake_rumble = m ? reinterpret_cast<FakeRumbleFn>(GetProcAddress(m, "KilnFakeRumble")) : nullptr;
    auto set = m ? reinterpret_cast<void(WINAPI*)(WORD)>(GetProcAddress(m, "KilnFakeXInputSet")) : nullptr;
    auto* set_state = m ? reinterpret_cast<uint8_t*>(GetProcAddress(m, "XInputSetState")) : nullptr;
    check(g_fake_rumble && set && set_state, "rumble: this exe's xinput1_4.dll is the test's (WINEDLLOVERRIDES xinput1_4=n)");
    if (!g_fake_rumble || !set || !set_state) return;
    // bad arguments
    KilnUiRumble bad = r;
    bad.controller = 4;
    check(t->rumble_play(11, &bad, &h) == KILN_ERR_INVALID_ARGUMENT, "rumble: controller 4 refused");
    bad = r;
    bad.low = std::nanf("");
    check(t->rumble_play(11, &bad, &h) == KILN_ERR_INVALID_ARGUMENT, "rumble: NaN refused");
    bad = r;
    bad.flags = KILN_UI_RUMBLE_FADE;  // with duration 0
    check(t->rumble_play(11, &bad, &h) == KILN_ERR_INVALID_ARGUMENT, "rumble: a fade without a duration refused");
    bad = r;
    bad.flags = 2;
    check(t->rumble_play(11, &bad, &h) == KILN_ERR_INVALID_ARGUMENT, "rumble: an unknown flag refused");
    bad = r;
    bad.size = 8;
    check(t->rumble_play(11, &bad, &h) == KILN_ERR_INVALID_ARGUMENT, "rumble: a short record refused");
    check(t->rumble_play(11, nullptr, &h) == KILN_ERR_INVALID_ARGUMENT, "rumble: NULL refused");
    // kiln#401: the adaptive triggers through the real table; Wine has no DualSense backend, so nothing plays
    KilnUiTrigger pull{sizeof(KilnUiTrigger), 0, KILN_UI_TRIGGER_R2, KILN_UI_TRIGGER_RESISTANCE, 0, 0, 8, 0, 100};
    check(t->trigger_play(11, &pull, &h) == KILN_ERR_UNAVAILABLE && h == 0, "triggers: no DualSense backend: UNAVAILABLE");
    pull.strength = 9;
    check(t->trigger_play(11, &pull, &h) == KILN_ERR_INVALID_ARGUMENT, "triggers: strength 9 refused");
    check(t->trigger_stop(1) == KILN_ERR_NOT_FOUND && t->trigger_stop_owner(11) == 0, "triggers: nothing to stop");
    check(t->trigger_get(1, &pull) == KILN_ERR_NOT_FOUND, "triggers: no active effect to read");
    KilnUiTriggerState pulled{};
    pulled.size = sizeof pulled;
    check(t->trigger_state(0, &pulled) == KILN_ERR_UNAVAILABLE && pulled.effects == 0 && pulled.playing == 0 &&
              pulled.backend == KILN_UI_PAD_BACKEND_NONE,
          "triggers: the state says that none can be reached");
    // the effect the game requests: this process is not the game, so there is nothing to tap
    KilnUiGameTrigger change{};
    uint32_t changes = 7;
    check(t->game_trigger_listen(11, &h) == KILN_ERR_UNAVAILABLE && h == 0, "game triggers: not on this build: UNAVAILABLE");
    check(t->game_trigger_listen(11, nullptr) == KILN_ERR_INVALID_ARGUMENT, "game triggers: no handle to fill refused");
    check(t->game_trigger_unlisten(1) == KILN_ERR_NOT_FOUND, "game triggers: nobody listens");
    check(t->game_trigger_read(0, &change, sizeof change, 1, &changes) == KILN_OK && changes == 0, "game triggers: no change yet");
    check(t->game_trigger_read(0, &change, sizeof change - 1, 1, &changes) == KILN_ERR_INVALID_ARGUMENT &&
              t->game_trigger_read(0, nullptr, sizeof change, 1, &changes) == KILN_ERR_INVALID_ARGUMENT,
          "game triggers: a short record and no record refused");
    flushed();
    check(fake_motors(0).sets == 0, "rumble: nothing refused reached XInput");
    {
        LPTOP_LEVEL_EXCEPTION_FILTER cur = SetUnhandledExceptionFilter(nullptr);
        SetUnhandledExceptionFilter(cur);
        check(cur == &test_prev_filter, "rumble: no crash filter of Kiln's before a motor ran");
    }
    // 1. before any poll (no XInput hook): the loaded library's XInputSetState, until stopped
    r.low = 0.5f;
    r.high = 0.25f;
    check(t->rumble_play(11, &r, &h) == KILN_OK && h != 0, "rumble: plays on controller 0");
    flushed();
    Motors2 a = fake_motors(0);
    check(a.sets == 1 && a.left == 32768 && a.right == 16384, "rumble: XInputSetState(0) got 32768/16384 (%ld calls, %u/%u)", a.sets,
          a.left, a.right);
    st = KilnUiRumbleState{};
    st.size = sizeof st;
    check(t->rumble_state(0, &st) == KILN_OK && st.effects == 1 && st.low == 0.5f && st.last_result == 0 && st.sets == 1,
          "rumble: state: one effect, 0.5, ERROR_SUCCESS, 1 call");
    // 2. mixing: a weaker effect changes nothing (no call), a stronger high motor raises only that one
    KilnUiRumble weak = r;
    weak.low = 0.1f;
    weak.high = 0.1f;
    KilnHandle hw = 0;
    check(t->rumble_play(12, &weak, &hw) == KILN_OK, "rumble: a weaker effect");
    flushed();
    check(fake_motors(0).sets == 1, "rumble: a weaker effect sends nothing");
    KilnUiRumble hi = r;
    hi.low = 0.f;
    hi.high = 1.f;
    KilnHandle hh = 0;
    check(t->rumble_play(12, &hi, &hh) == KILN_OK, "rumble: a third effect");
    flushed();
    a = fake_motors(0);
    check(a.sets == 2 && a.left == 32768 && a.right == 65535, "rumble: each motor the strongest (%u/%u)", a.left, a.right);
    check(t->rumble_stop(hh) == KILN_OK && t->rumble_stop(hh) == KILN_ERR_NOT_FOUND, "rumble: stop, twice");
    flushed();
    a = fake_motors(0);
    check(a.left == 32768 && a.right == 16384, "rumble: back to the first effect (%u/%u)", a.left, a.right);
    // 3. an owner's effects go when the core revokes it; its later plays are refused
    check(t->rumble_stop_owner(12) == 1, "rumble: stop_owner ends owner 12's weak effect");
    kui::owner_retiring(11, nullptr);
    flushed();
    a = fake_motors(0);
    check(a.left == 0 && a.right == 0, "rumble: owner 11 revoked: the motors stop (%u/%u)", a.left, a.right);
    check(t->rumble_play(11, &r, &h) == KILN_ERR_REVOKED, "rumble: a revoked owner's play is refused");
    // The audio callback can start another effect while its mod unloads. Even an effect with no end
    // time must be gone once both calls have returned.
    uint32_t left = 0;
    for (KilnOwner owner = 100; owner < 116; ++owner) {
        std::atomic<bool> started{false};
        std::thread sound([&] {
            KilnHandle effect = 0;
            for (int i = 0; i < 64; ++i) {
                const KilnResult rc = t->rumble_play(owner, &r, &effect);
                started.store(true);
                if (rc != KILN_OK) break;
            }
        });
        while (!started.load()) std::this_thread::yield();
        kui::owner_retiring(owner, nullptr);
        sound.join();
        left += t->rumble_stop_owner(owner);
    }
    flushed();
    check(left == 0 && fake_motors(0).left == 0, "rumble: retiring during play leaves no effects (%u left)", left);
    // 4. an end and a fade by themselves (the thread-pool timer)
    KilnUiRumble timed = r;
    timed.low = 1.f;
    timed.duration_ms = 60;
    const KilnResult timed_rc = t->rumble_play(13, &timed, &h);
    flushed();
    check(timed_rc == KILN_OK && fake_motors(0).left == 65535, "rumble: a 60 ms effect starts");
    const bool ended = wait_for(0, 0, 2000);
    check(ended, "rumble: it ends by itself (left %u)", fake_motors(0).left);
    KilnUiRumble fade = timed;
    fade.duration_ms = 400;
    fade.flags = KILN_UI_RUMBLE_FADE;
    const LONG before_fade = fake_motors(0).sets;
    check(t->rumble_play(13, &fade, &h) == KILN_OK, "rumble: a 400 ms fade");
    Sleep(200);
    const Motors2 mid = fake_motors(0);
    check(mid.left > 6000 && mid.left < 60000 && mid.sets > before_fade + 2, "rumble: half way the fade is part way down (%u, %ld steps)",
          mid.left, mid.sets - before_fade);
    check(wait_for(0, 0, 2000), "rumble: the fade ends at 0");
    // 5. the active controller: the one the player last moved (the game's polls through Kiln's hook)
    kui::g_overlay_mode = kui::OverlayMode::on;
    kui::input_xinput_game_ready("test: the game's first swapchain");
    auto* ex = reinterpret_cast<XPollFn>(GetProcAddress(m, MAKEINTRESOURCEA(100)));
    set(0x1000);
    XPad p{};
    ex(0, &p);
    ex(1, &p);  // not connected
    set(0);
    KilnUiRumble act = r;
    act.controller = KILN_UI_PAD_ACTIVE;
    act.low = 0.75f;
    const KilnResult act_rc = t->rumble_play(14, &act, &h);
    flushed();
    const WORD act_left = fake_motors(0).left;
    check(act_rc == KILN_OK && act_left == 49151, "rumble: ACTIVE is controller 0 (%u)", act_left);
    check(fake_motors(1).sets == 0, "rumble: nothing went to controller 1");
    t->rumble_stop(h);
    flushed();
    // 6. a hook at XInputSetState's entry (Steam Input's) gets Kiln's calls
    static SafetyHookInline steam = safetyhook::create_inline(set_state, reinterpret_cast<void*>(&steam_set_state));
    g_steam_next = steam ? steam.original<XSetFn>() : nullptr;
    check(g_steam_next != nullptr, "rumble: the Steam-like hook is made");
    if (g_steam_next) {
        const LONG saw = g_steam_saw;
        const KilnResult rc = t->rumble_play(14, &act, &h);
        flushed();
        const LONG calls = g_steam_saw - saw;
        check(rc == KILN_OK && calls == 1 && fake_motors(0).left == 49151,
              "rumble: Kiln's call goes through the hook at the export's entry (%ld)", calls);
        // a slow write (the hook waits): the caller (the game's sound call, its window procedure) never waits for it
        g_steam_gate = CreateEventW(nullptr, TRUE, FALSE, nullptr);
        KilnUiRumble slow = act;
        slow.low = 1.f;  // stronger: a write that waits in the hook
        KilnHandle hs = 0;
        const uint64_t t0 = GetTickCount64();
        const KilnResult slow_rc = t->rumble_play(14, &slow, &hs);
        KilnUiRumbleState busy{};
        busy.size = sizeof busy;
        const KilnResult busy_rc = t->rumble_state(0, &busy);  // g_mu is free while the write waits
        const uint64_t took = GetTickCount64() - t0;
        Sleep(50);
        check(slow_rc == KILN_OK && busy_rc == KILN_OK && busy.effects == 2 && took < 1000 && fake_motors(0).left == 49151,
              "rumble: play and state return while XInputSetState is still busy (%llu ms)", static_cast<unsigned long long>(took));
        SetEvent(g_steam_gate);
        flushed();
        check(fake_motors(0).left == 65535, "rumble: the slow write arrives (%u)", fake_motors(0).left);
        CloseHandle(g_steam_gate);
        g_steam_gate = nullptr;
        t->rumble_stop(hs);
        flushed();
        check(fake_motors(0).left == 49151, "rumble: the slow write done, back to the stronger effect (%u)", fake_motors(0).left);
    }
    // 6b. the game window not in front (WM_ACTIVATEAPP 0): motors 0 while the effects keep playing; back with it
    const LONG before_focus = fake_motors(0).sets;
    kui::rumble_focus(false);
    flushed();
    st = KilnUiRumbleState{};
    st.size = sizeof st;
    check(fake_motors(0).left == 0 && fake_motors(0).sets == before_focus + 1 && t->rumble_state(0, &st) == KILN_OK && st.effects == 1,
          "rumble: another application in front: the motors stop, the effect stays (%u, %u effects)", fake_motors(0).left, st.effects);
    kui::rumble_focus(false);  // again: nothing new
    flushed();
    check(fake_motors(0).sets == before_focus + 1, "rumble: a second focus loss sends nothing");
    kui::rumble_focus(true);
    flushed();
    check(fake_motors(0).left == 49151, "rumble: the game in front again: the motors run again (%u)", fake_motors(0).left);
    // 6c. controller 0 unplugged and plugged in again (the game's polls through Kiln's hook): what runs is sent again
    auto connected = reinterpret_cast<void(WINAPI*)(LONG)>(GetProcAddress(m, "KilnFakeXInputConnected"));
    check(connected != nullptr, "rumble: the fake can unplug controller 0");
    if (connected) {
        connected(0);
        ex(0, &p);  // the game's poll: not connected
        connected(1);
        const LONG before_plug = fake_motors(0).sets;
        ex(0, &p);  // connected again
        flushed();
        check(fake_motors(0).sets == before_plug + 1 && fake_motors(0).left == 49151,
              "rumble: plugged in again: the running effect is sent again (%ld sets)", fake_motors(0).sets - before_plug);
        ex(0, &p);  // still connected: nothing new
        flushed();
        check(fake_motors(0).sets == before_plug + 1, "rumble: a poll of a connected pad sends nothing");
    }
    // 6d. a crash with a motor running: Kiln's filter (made with the first motor above 0) stops them, then hands the crash
    // on to the filter that was there before
    {
        LPTOP_LEVEL_EXCEPTION_FILTER cur = SetUnhandledExceptionFilter(nullptr);
        SetUnhandledExceptionFilter(cur);
        check(cur && cur != &test_prev_filter, "rumble: Kiln's crash filter sits over the game's");
        if (cur && cur != &test_prev_filter) {
            EXCEPTION_RECORD rec{};
            rec.ExceptionCode = EXCEPTION_ACCESS_VIOLATION;
            CONTEXT ctx{};
            EXCEPTION_POINTERS ep{&rec, &ctx};
            const LONG prev_calls = g_prev_filter_calls;
            const LONG answer = cur(&ep);
            check(answer == 0x5A && g_prev_filter_calls == prev_calls + 1, "rumble: the crash goes on to the game's filter (%ld)", answer);
            check(fake_motors(0).left == 0 && fake_motors(0).right == 0, "rumble: the crash stopped the motors (%u/%u)",
                  fake_motors(0).left, fake_motors(0).right);
        }
        SetUnhandledExceptionFilter(&test_prev_filter);
    }
    t->rumble_stop(h);
    flushed();
    // 7. the setting
    float strength = 0;
    check(t->game_rumble(&strength) == 0 && strength == 1.f, "rumble: the setting is off by default, strength 1");
    check(t->set_game_rumble(1, 5.f) == KILN_OK && t->game_rumble(&strength) == 1 && strength == 2.f, "rumble: on, strength clamped to 2");
    check(t->set_game_rumble(0, std::nanf("")) == KILN_ERR_INVALID_ARGUMENT && t->game_rumble(nullptr) == 1, "rumble: NaN strength refused");
    // 8. the game window destroyed: every motor stops at once (no thread-pool pass to wait for)
    KilnUiRumble last = r;
    last.low = 1.f;
    check(t->rumble_play(15, &last, &h) == KILN_OK, "rumble: plays before the window goes");
    flushed();
    kui::rumble_window_gone();
    check(fake_motors(0).left == 0 && fake_motors(0).right == 0, "rumble: the game window destroyed: the motors stop at once");
    // 9. Kiln's exit stops every motor and starts nothing again
    kui::rumble_focus(true);
    flushed();
    check(fake_motors(0).left == 65535, "rumble: (the window back for the exit's check: %u)", fake_motors(0).left);
    kui::rumble_exit();
    check(fake_motors(0).left == 0 && fake_motors(0).right == 0, "rumble: Kiln's exit stops the motors");
    check(t->rumble_play(15, &r, &h) == KILN_ERR_UNAVAILABLE, "rumble: nothing starts after the exit");
}

// Issue 401: a wired DualSense as the game reads it, through DirectInput (dinput_pad.cpp), beside the test's xinput1_4.dll,
// in a fresh process ("pad-dinput"). The device is the test's: it answers the two properties Kiln asks for, and
// PadGame::read is the game's read (its slots: 0xFD7F50, after the four XInput polls). The exe answers as under Wine, so
// Kiln looks for no real controller and takes the lowest slot without an XInput controller.
void* (WINAPI* g_real_proc)(HMODULE, const char*) = nullptr;
void* WINAPI wine_proc(HMODULE m, const char* name) {
    if (reinterpret_cast<uintptr_t>(name) > 0xFFFF && std::strcmp(name, "wine_get_version") == 0)
        return reinterpret_cast<void*>(&wine_proc);
    return g_real_proc(m, name);
}

HMODULE (WINAPI* g_real_module)(const wchar_t*) = nullptr;
bool g_overlay_loaded = false;  // Steam's overlay
HMODULE WINAPI steam_module(const wchar_t* name) {
    if (g_overlay_loaded && name && _wcsicmp(name, L"GameOverlayRenderer64.dll") == 0) return g_real_module(nullptr);
    return g_real_module(name);
}

struct FakePad {
    void** calls;
    DWORD id = 0x0CE6054C;
    const wchar_t* path = L"\\\\?\\HID#VID_054C&PID_0CE6&MI_03#7&1&0&0000#{4d1e55b2-f16f-11cf-88cb-001111000030}";
    int asked = 0;
};
HRESULT WINAPI fake_property(FakePad* pad, const GUID& what, DIPROPHEADER* out) {
    ++pad->asked;
    if (&what == &DIPROP_VIDPID && out->dwSize == sizeof(DIPROPDWORD)) {
        reinterpret_cast<DIPROPDWORD*>(out)->dwData = pad->id;
        return DI_OK;
    }
    if (&what == &DIPROP_GUIDANDPATH && out->dwSize == sizeof(DIPROPGUIDANDPATH)) {
        wcscpy_s(reinterpret_cast<DIPROPGUIDANDPATH*>(out)->wszPath, pad->path);
        return DI_OK;
    }
    return DIERR_UNSUPPORTED;
}

struct PadGame {
    void* table[32] = {};
    FakePad pad{table};
    int reader = 0;  // its address stands for the game's reader
    PadGame() { table[5] = reinterpret_cast<void*>(&fake_property); }  // IDirectInputDevice8::GetProperty
    DIJOYSTATE2 last{};
    // one read of the game's; what it sees held (dinput_pad.h held()), or 0 after a failed one
    uint32_t read(std::initializer_list<int> down, HRESULT r = DI_OK, LONG lx = 0x7FFF) {
        namespace di = kiln::ui::dinput;
        last = {};
        di::idle(reinterpret_cast<di::State*>(&last));
        for (int b : down) last.rgbButtons[b] = 0x80;
        last.lX = lx;
        kui::dinput_pad_read(reinterpret_cast<uintptr_t>(&reader), &pad, r, &last);
        return r == DI_OK ? di::held(*reinterpret_cast<di::State*>(&last)) : 0;
    }
};

XPollFn g_poll_in_press = nullptr;    // a mod that polls controller 0 itself while it gets a press
XPollFn g_poll_in_release = nullptr;  // or a release
bool KILN_CALL poll_in_press(const KilnUiKey* k, void* user) {
    XPad p{};
    if (k->down && g_poll_in_press) std::exchange(g_poll_in_press, nullptr)(0, &p);
    const bool keep = key_collect(k, user);
    if (!k->down && g_poll_in_release) std::exchange(g_poll_in_release, nullptr)(0, &p);
    return keep;
}

// Kiln's core as the hook asks it: the place and the two offsets, and kiln.hooks.
struct PadCore {
    bool feature = false;
    KilnResult answer = KILN_OK;
    int32_t priority = 0;
    uintptr_t target = 0;
    KilnMidFn fn = nullptr;
    int installs = 0;
    std::vector<std::string> rows;  // what was reported to kiln.caps: "<name> <state> <reason> <text>"
} g_core;
bool KILN_CALL core_feature(KilnStr name) {
    return g_core.feature && std::string(name.ptr, name.len) == "ui.pad_input.dinput";
}
KilnResult KILN_CALL core_symbol(KilnStr name, uintptr_t* out) {
    *out = 0x1234;
    return std::string(name.ptr, name.len) == "dinput/PadStateRead" ? KILN_OK : KILN_ERR_NOT_FOUND;
}
KilnResult KILN_CALL core_constant(KilnStr name, int64_t* out) {
    const std::string n(name.ptr, name.len);
    *out = n == "dinput/reader.device" ? 8 : 0xB0;  // rbp-0x50 as sigdb gives it: the byte, without a sign
    return n == "dinput/reader.device" || n == "dinput/read.state" ? KILN_OK : KILN_ERR_NOT_FOUND;
}
KilnResult KILN_CALL core_mid(KilnOwner, uintptr_t target, const KilnHookOrder* order, KilnMidFn fn, void*, KilnHandle*, uint32_t*) {
    ++g_core.installs;
    g_core.priority = order->priority;
    g_core.target = target;
    g_core.fn = fn;
    return g_core.answer;
}
KilnResult KILN_CALL core_report(KilnOwner, KilnStr name, uint32_t state, uint32_t reason, KilnStr text) {
    g_core.rows.push_back(std::string(name.ptr, name.len) + " " + std::to_string(state) + " " + std::to_string(reason) + " " +
                          std::string(text.ptr, text.len));
    return KILN_OK;
}
KilnHooksApi g_core_hooks{};
KilnCapsApi g_core_caps{};
const void* KILN_CALL core_service(KilnStr name, uint32_t) {
    const std::string n(name.ptr, name.len);
    if (n == KILN_CAPS_SERVICE) return &g_core_caps;
    return n == KILN_HOOKS_SERVICE ? &g_core_hooks : nullptr;
}

void core_with_pads() {
    g_core_hooks.header = {sizeof g_core_hooks, KILN_HOOKS_VERSION};
    g_core_hooks.mid2_checked = &core_mid;
    g_core_caps.header = {sizeof g_core_caps, KILN_CAPS_VERSION};
    g_core_caps.report = &core_report;
    g_fake_api = {};
    g_fake_api.size = sizeof g_fake_api;
    g_fake_api.service = &core_service;
    g_fake_api.feature = &core_feature;
    g_fake_api.symbol = &core_symbol;
    g_fake_api.constant = &core_constant;
    kui::g_api = &g_fake_api;
}

// The game's build has no such place ("pad-dinput-off"): nothing is hooked, and XInput works as before.
void pad_dinput_off() {
    core_with_pads();
    HMODULE m = LoadLibraryW(L"xinput1_4.dll");
    auto set = m ? reinterpret_cast<void(WINAPI*)(WORD)>(GetProcAddress(m, "KilnFakeXInputSet")) : nullptr;
    const auto ex = m ? reinterpret_cast<XPollFn>(GetProcAddress(m, MAKEINTRESOURCEA(100))) : nullptr;
    check(set && ex, "dinput off: this exe's xinput1_4.dll is the test's");
    if (!set || !ex) return;
    kui::dinput_pad_install();
    g_core.feature = true;
    kui::dinput_pad_install();
    check(g_core.installs == 0, "dinput off: the feature is missing: no hook, and it is not asked for again");
    check(g_core.rows.empty(), "dinput off: its capability row is the core's own (%zu reports)", g_core.rows.size());
    KilnUiPadState s{};
    s.size = sizeof s;
    check(kui::input_pad_state(0, &s) == KILN_ERR_UNAVAILABLE, "dinput off: no source yet");
    kui::input_hook_xinput();
    set(0x1000);
    XPad p{};
    check(ex(0, &p) == ERROR_SUCCESS && p.buttons == 0x1000 && kui::input_pad_state(0, &s) == KILN_OK && s.connected &&
              (s.buttons & 0x1000), "dinput off: XInput's pad is Kiln's as before");
}

// The game's build has the place, but the hook fails for good ("pad-dinput-fail"): Capabilities says so.
void pad_dinput_fail() {
    core_with_pads();
    g_core.feature = true;
    g_core.answer = KILN_ERR_INTERNAL;
    kui::dinput_pad_install();
    kui::dinput_pad_install();
    check(g_core.installs == 1, "dinput fail: not tried again (%d)", g_core.installs);
    const std::string row = "ui.pad_input.dinput " + std::to_string(KILN_CAP_UNAVAILABLE) + " " +
                            std::to_string(KILN_CAP_REASON_FAULTED) + " the hook failed";
    check(g_core.rows.size() == 1 && g_core.rows[0].rfind(row, 0) == 0, "dinput fail: the capability row says why:%s",
          join(g_core.rows).c_str());
}

// The hook itself: where it goes, a second try after a thread could not be checked, and what it reads from the registers.
void pad_dinput_hook() {
    core_with_pads();
    g_core.feature = true;
    g_core.answer = KILN_HOOKS_ERR_UNCHECKED;
    kui::dinput_pad_install();
    kui::dinput_pad_install();
    check(kui::g_pads_later == 1, "dinput: kiln.log says once that the hook is still to come (%d)", kui::g_pads_later.load());
    g_core.answer = KILN_OK;
    kui::dinput_pad_install();
    kui::dinput_pad_install();
    check(g_core.installs == 3 && g_core.target == 0x1234, "dinput: a thread not checked: tried again, then hooked once (%d)",
          g_core.installs);
    check(g_core.rows.empty(), "dinput: a hook still to come is no failure for Capabilities (%zu reports)", g_core.rows.size());
    check(g_core.priority > 0, "dinput: before the hooks of mods at the same place");
    KilnUiPadState s{};
    s.size = sizeof s;
    check(kui::input_pad_state(0, &s) == KILN_OK, "dinput: PadInput answers without an XInput library");
    if (!g_core.fn) return;
    void* table[32] = {};
    table[5] = reinterpret_cast<void*>(&fake_property);
    FakePad pad{table};
    void* reader[2] = {nullptr, &pad};  // the device at +8
    unsigned char frame[0x200] = {};    // the state at rbp-0x50
    auto* state = reinterpret_cast<DIJOYSTATE2*>(frame + 0x20);
    kiln::ui::dinput::idle(reinterpret_cast<kiln::ui::dinput::State*>(state));
    state->rgbButtons[1] = 0x80;
    KilnRegisters regs{};
    regs.rbx = reinterpret_cast<uintptr_t>(reader);
    regs.rbp = reinterpret_cast<uintptr_t>(frame) + 0x70;
    kui::g_menu_open = true;
    regs.rax = static_cast<uint32_t>(DIERR_INPUTLOST);
    g_core.fn(&regs, nullptr);
    check(pad.asked == 0 && state->rgbButtons[1] == 0x80, "dinput: a failed read is left as it is");
    regs.rax = DI_OK;
    g_core.fn(&regs, nullptr);
    check(state->rgbButtons[1] == 0 && state->lX == 0x7FFF, "dinput: the hook finds the device and the state");
    kui::g_menu_open = false;
    kui::g_api = nullptr;
}

void pad_dinput() {
    using Lines = std::vector<std::string>;
    constexpr int kCross = 1, kCircle = 2, kTouch = 13;
    constexpr uint32_t kA = 0x1000, kB = 0x2000;
    const Lines press_a{"vk=524 down=1"}, release_a{"vk=524 down=0"};
    check(patch_import("GetProcAddress", reinterpret_cast<void*>(&wine_proc), reinterpret_cast<void**>(&g_real_proc)),
          "dinput: this exe answers as under Wine (no real controller is looked for)");
    check(patch_import("GetModuleHandleW", reinterpret_cast<void*>(&steam_module), reinterpret_cast<void**>(&g_real_module)),
          "dinput: this exe can answer as with Steam's overlay");
    HMODULE m = LoadLibraryW(L"xinput1_4.dll");
    auto set = m ? reinterpret_cast<void(WINAPI*)(WORD)>(GetProcAddress(m, "KilnFakeXInputSet")) : nullptr;
    auto plug = m ? reinterpret_cast<void(WINAPI*)(LONG)>(GetProcAddress(m, "KilnFakeXInputConnected")) : nullptr;
    const auto ex = m ? reinterpret_cast<XPollFn>(GetProcAddress(m, MAKEINTRESOURCEA(100))) : nullptr;
    check(set && plug && ex, "dinput: this exe's xinput1_4.dll is the test's");
    if (!set || !plug || !ex || !g_real_proc) return;
    kui::input_hook_xinput();
    plug(0);
    auto xinput = [&] {
        XPad p{};
        return ex(0, &p) == ERROR_SUCCESS ? static_cast<int>(p.buttons) : -1;
    };
    KeyLog keys;
    KilnHandle kh = 0;
    check(kui::keys_subscribe(41, &poll_in_press, &keys, KILN_UI_KEYS_PAD, &kh) == KILN_OK, "dinput: a mod's Pad: bindings");
    auto took = [&](KeyLog& log) { return std::exchange(log.lines, {}); };
    auto state = [](uint32_t c) {
        KilnUiPadState s{};
        s.size = sizeof s;
        kui::input_pad_state(c, &s);
        return s;
    };
    PadGame g;

    // 1. the search starts at the game's next UI frame, whether or not Kiln draws; until then the pad is the game's alone
    check(g.read({kCross}) == kA && took(keys).empty(), "dinput: no slot yet: the game's alone");
    kui::own_world_poll();  // the game's UI frame
    check(g.read({kCross}) == kA && took(keys).empty() && state(0).connected,
          "dinput: a slot now; A, down since before, is no press");
    g.read({});
    const int asked = g.pad.asked;
    check(g.read({kCross}) == kA && took(keys) == press_a && (state(0).buttons & kA), "dinput: A pressed: a press for the mod");
    check(g.read({kCross}) == kA && took(keys).empty(), "dinput: A held: nothing new");
    check(g.read({}) == 0 && took(keys) == release_a, "dinput: A let go: its release");
    check(g.pad.asked == asked, "dinput: the device is asked who it is only once");
    check(kui::input_xinput_connected_mask() == 0, "dinput: the pad does not count as an XInput controller");
    check(xinput() == -1 && state(0).connected, "dinput: XInput finds nobody at controller 0: the DualSense keeps it");

    // 2. Kiln's menu: idle for the game; B goes back, and stays hidden until let go, also over a lost and found pad
    kui::g_menu_open = true;
    check(g.read({}, DI_OK, 0) == 0 && g.last.lX == 0x7FFF, "dinput: menu open: idle, the stick too");
    size_t before = kui::g_kiln_keys.size();
    check(g.read({kCircle, kTouch}) == 0 && escapes(before) == 1, "dinput: B in the menu: one Escape, idle for the game");
    check(g.read({kCircle, kTouch}) == 0 && escapes(before) == 1, "dinput: B held: no second Escape");
    kui::g_menu_open = false;
    check(g.read({kCircle, kTouch}) == 0, "dinput: the menu closed: B and the touchpad click stay hidden");
    took(keys);
    g.read({}, DIERR_NOTACQUIRED);  // the window left and entered again: the first read fails
    check(!state(0).connected, "dinput: a lost pad is not connected");
    check(g.read({kCircle}) == 0, "dinput: B still down after it: still not the game's");
    g.read({});
    check(g.read({kCircle}) == kB, "dinput: the next B is the game's");
    g.read({});
    took(keys);

    // 3. gone with a button down: one release, nothing stays held; the same button still down is no new press
    for (HRESULT r : {DIERR_INPUTLOST, DIERR_NOTACQUIRED, DIERR_NOTINITIALIZED, DIERR_INVALIDPARAM}) {
        g.read({kCross});
        g.read({}, r);
        g.read({}, r);
        check(took(keys) == Lines{"vk=524 down=1", "vk=524 down=0"} && !state(0).connected && !(state(0).buttons & kA),
              "dinput: lost (%08lx) with A down: one release", static_cast<unsigned long>(r));
        check(g.read({kCross}) == kA && took(keys).empty(), "dinput: back with A still down: no press");
        g.read({});
    }
    g.read({kCross});
    g.read({}, E_PENDING);
    g.read({}, E_FAIL);
    check(g.read({kCross}) == kA && took(keys) == press_a, "dinput: another error releases nothing, as in the game");
    g.read({});
    took(keys);

    // 4. an XInput controller comes: it has controller 0 at its first poll, the DualSense goes on at 1
    g.read({kCross});
    took(keys);
    plug(1);
    set(kA);
    check(xinput() == kA && took(keys) == Lines{"vk=524 down=0", "vk=524 down=1"},
          "dinput: XInput takes controller 0: the DualSense's A is let go, then XInput's own A goes down");
    check(g.read({kCross}) == kA && took(keys).empty() && state(1).connected && state(0).connected,
          "dinput: the DualSense is controller 1, its A no press there");
    set(0);
    xinput();
    g.read({});
    took(keys);
    g.read({kCross});
    check(took(keys) == press_a && (state(1).buttons & kA) && !(state(0).buttons & kA), "dinput: A at controller 1");
    g.read({});
    // it goes again with A down: its own clean-up, once; the DualSense stays where it is
    set(kA);
    xinput();
    plug(0);
    took(keys);
    check(xinput() == -1 && took(keys) == release_a && !state(0).connected && state(1).connected,
          "dinput: XInput gone: its A is let go, controller 1 stays the DualSense's");
    set(0);
    g.read({}, DIERR_INPUTLOST);
    g.read({});
    check(state(0).connected && !state(1).connected, "dinput: found again: the lowest free controller");

    // 5. XInput came and went between two reads of the game's, A down all the time
    g.read({kCross});
    plug(1), xinput(), plug(0), xinput();
    took(keys);
    check(g.read({kCross}) == kA && took(keys).empty() && state(0).connected, "dinput: XInput came and went: no second press");
    g.read({});

    // 6. a mod polls controller 0 while it gets the press, and an XInput pad is there now
    plug(1);
    took(keys);
    g_poll_in_press = ex;
    check(g.read({kCross}) == kA, "dinput: the slot goes to XInput inside the press: the game still gets A");
    check(state(0).connected && !(state(0).buttons & kA), "dinput: nothing of the DualSense stays in XInput's slot");
    g.read({});
    took(keys);
    plug(0), xinput();
    g.read({}, DIERR_INPUTLOST);

    // 7. a kept press stays the mod's, also when the pad's slot changes under it
    g.read({});
    keys.take_vk = 0x20D;
    check(g.read({kCircle}) == 0, "dinput: a mod keeps B: not the game's");
    plug(1), xinput();
    check(g.read({kCircle}) == 0 && state(1).connected, "dinput: the slot changed: B is still not the game's");
    keys.take_vk = 0;
    g.read({});
    check(g.read({kCircle}) == kB, "dinput: the next B is the game's");
    // and one held over a slot change, then the menu opens and closes
    plug(0), xinput();
    g.read({}, DIERR_INPUTLOST);
    g.read({kCross});
    kui::g_menu_open = true;
    const uint32_t in_menu = g.read({kCross});
    kui::g_menu_open = false;
    check(in_menu == 0 && g.read({kCross}) == 0, "dinput: A over a slot change and a menu: no press for the game");
    g.read({});
    took(keys);

    // 7b. a mod polls controller 0 while it gets the release of a lost pad, and an XInput pad is there now
    g.read({kCross});
    took(keys);
    plug(1), set(kA);
    g_poll_in_release = ex;
    g.read({}, DIERR_INPUTLOST);
    check(state(0).connected && (state(0).buttons & kA) && took(keys) == Lines{"vk=524 down=0", "vk=524 down=1"},
          "dinput: the slot goes to XInput inside the release: its state stays");
    check(xinput() == kA && took(keys).empty(), "dinput: and its A is one press");
    g.read({});
    check(state(0).connected && state(1).connected, "dinput: the DualSense is controller 1");
    set(0), xinput();

    // 7c. Steam may present the DualSense as that XInput pad: its slot is given back, with a button down
    g.read({kCross});
    took(keys);
    g_overlay_loaded = true;
    check(g.read({kCross}) == kA && took(keys) == release_a && !state(1).connected, "dinput: left to Steam: A is let go");
    kui::g_menu_open = true;
    check(g.read({kCross}) == 0, "dinput: left to Steam: the game still gets an idle pad in Kiln's menu");
    kui::g_menu_open = false;
    g_overlay_loaded = false;
    check(g.read({kCross}) == 0 && took(keys).empty() && state(1).connected, "dinput: back from Steam with A down: no press");
    g.read({});
    plug(0), xinput();

    // 7d. two DualSenses: each its own controller
    {
        PadGame second;
        g.read({}, DIERR_INPUTLOST);
        g.read({});
        second.read({});
        took(keys);
        second.read({kCross});
        check(state(0).connected && !(state(0).buttons & kA) && (state(1).buttons & kA) && took(keys) == press_a,
              "dinput: a second DualSense is controller 1");
        second.read({}, DIERR_INPUTLOST);
        check(state(0).connected && !state(1).connected && took(keys) == release_a, "dinput: it goes, the first one stays");
    }

    // 8. XInput polled on another thread while the pad is read: nothing stays held, every press has its release
    {
        std::atomic<bool> stop{false};
        std::thread other([&] {
            for (LONG i = 0; !stop; ++i) {
                plug(i & 1);
                XPad p{};
                ex(0, &p);
            }
        });
        for (int i = 0; i < 20000; ++i) {
            if (i % 2) g.read({kCross});
            else g.read({});
        }
        stop = true;
        other.join();
        plug(0), xinput();
        g.read({});
        int held = 0;
        bool order = true;
        for (const auto& l : took(keys)) {
            held += l == press_a[0] ? 1 : -1;
            order = order && (held == 0 || held == 1);
        }
        check(held == 0 && order, "dinput: polls on two threads: every press has its release (%d left)", held);
    }

    // 9. other pads are the game's alone: a DualSense Edge, a DualShock 4, a DualSense over Bluetooth
    for (DWORD id : {0x0DF2054Cul, 0x05C4054Cul, 0x0CE6054Cul}) {
        PadGame other;
        other.pad.id = id;
        other.pad.path = L"\\\\?\\HID#{00001124-0000-1000-8000-00805F9B34FB}_VID&0002054C_PID&0CE6#8&1&0&0000#{4d1e55b2}";
        kui::g_menu_open = true;
        check(other.read({kCross}) == kA && took(keys).empty() && other.pad.asked > 0, "dinput: %08lx: left as it is", id);
        kui::g_menu_open = false;
        other.read({}, DIERR_INPUTLOST);  // the next one may come at this one's address
    }
    kui::keys_unsubscribe(kh);
}

// A mod's press handler is busy with a controller while another thread polls ("pad-locks <case>", a fresh process each: a
// case that hangs ends it). The handler may itself wait for the polling thread, so no poll may wait for the handler.
struct Signal {
    HANDLE h = CreateEventW(nullptr, TRUE, FALSE, nullptr);
    void set() { SetEvent(h); }
    void wait() { WaitForSingleObject(h, INFINITE); }
};
struct BusyMod {
    KeyLog log;
    std::function<void()> then;  // what it does with the next key it gets, once
};
bool KILN_CALL busy_key(const KilnUiKey* k, void* user) {
    auto* mod = static_cast<BusyMod*>(user);
    const bool keep = key_collect(k, &mod->log);
    if (const auto then = std::exchange(mod->then, nullptr)) then();
    return keep;
}

void pad_locks(int which) {
    using Lines = std::vector<std::string>;
    constexpr int kCross = 1, kCircle = 2;
    constexpr int kA = 0x1000, kB = 0x2000, kX = 0x4000;
    const std::string a_down = "vk=524 down=1", a_up = "vk=524 down=0", b_down = "vk=525 down=1",
                      b_up = "vk=525 down=0";
    check(patch_import("GetProcAddress", reinterpret_cast<void*>(&wine_proc), reinterpret_cast<void**>(&g_real_proc)),
          "locks: this exe answers as under Wine (no real controller is looked for)");
    HMODULE m = LoadLibraryW(L"xinput1_4.dll");
    auto set = m ? reinterpret_cast<void(WINAPI*)(WORD)>(GetProcAddress(m, "KilnFakeXInputSet")) : nullptr;
    auto plug = m ? reinterpret_cast<void(WINAPI*)(LONG)>(GetProcAddress(m, "KilnFakeXInputConnected")) : nullptr;
    auto second = m ? reinterpret_cast<void(WINAPI*)(LONG)>(GetProcAddress(m, "KilnFakeXInputSecond")) : nullptr;
    const auto ex = m ? reinterpret_cast<XPollFn>(GetProcAddress(m, MAKEINTRESOURCEA(100))) : nullptr;
    check(set && plug && second && ex, "locks: this exe's xinput1_4.dll is the test's");
    if (!set || !plug || !second || !ex) return;
    std::thread([which] {
        Sleep(30000);  // (a full runner is slow; a run that works takes under a second)
        std::printf("FAIL locks %d: a poll and a mod's press handler wait for each other\n", which);
        std::fflush(stdout);
        TerminateProcess(GetCurrentProcess(), 1);
    }).detach();
    kui::input_hook_xinput();
    auto poll = [&](DWORD c) {
        XPad p{};
        return ex(c, &p) == ERROR_SUCCESS ? static_cast<int>(p.buttons) : -1;
    };
    auto state = [](uint32_t c) {
        KilnUiPadState s{};
        s.size = sizeof s;
        kui::input_pad_state(c, &s);
        return s;
    };
    BusyMod mod;
    KilnHandle kh = 0;
    check(kui::keys_subscribe(41, &busy_key, &mod, KILN_UI_KEYS_PAD, &kh) == KILN_OK, "locks: a mod's Pad: bindings");
    auto took = [&] { return std::exchange(mod.log.lines, {}); };
    poll(0);
    Signal inside, go;
    std::thread other;
    int first = -2, seen = -2;
    if (which == 1) {
        // controller 0's press: the mod polls controller 1, while controller 1's press waits for that same mod
        second(0), poll(1);
        set(kA), second(kB);
        mod.then = [&] {
            inside.set();
            go.wait();
            Sleep(1000);  // the other thread is in its poll by then
            seen = poll(1);
        };
        other = std::thread([&] { first = poll(0); });
        inside.wait();
        go.set();
        const int late = poll(1);
        other.join();
        check(seen == 0, "locks: B's press is not decided yet: the mod's own poll does not show it (%d)", seen);
        check(first == kA && late == kB && took() == Lines{a_down, b_down}, "locks: both presses arrived, once each");
        check(poll(1) == kB && took().empty(), "locks: and B is held");
    } else if (which == 2) {
        // the mod waits for a lock of its own, and the thread that holds it polls the same controller. X is held all along
        // and the game's: it stays so in the poll that did not get the controller
        std::mutex own;
        for (const bool keeps : {false, true}) {
            mod.log.take_vk = keeps ? 0x20C : 0;
            set(0), poll(0), took();
            set(kX), poll(0), took();
            set(kX | kA);
            ResetEvent(inside.h);
            mod.then = [&] {
                inside.set();
                std::lock_guard lk(own);
            };
            {
                std::lock_guard lk(own);
                other = std::thread([&] { first = poll(0); });
                inside.wait();
                seen = poll(0);
            }
            other.join();
            check(seen == kX, "locks: the game keeps X and does not see A before the mod decided (0x%x)", seen);
            check(first == (keeps ? kX : kX | kA) && poll(0) == first && took() == Lines{a_down},
                  "locks: then A is %s, and one press", keeps ? "the mod's" : "the game's");
            set(kX), poll(0);
            check(took() == Lines{a_up}, "locks: and one release");
        }
        // A kept and held: a later busy poll still hides it, and B's undecided press with it
        mod.log.take_vk = 0x20C;
        set(0), poll(0);
        set(kA), poll(0), took();
        set(kA | kB | kX);
        ResetEvent(inside.h);
        mod.then = [&] {
            inside.set();
            std::lock_guard lk(own);
        };
        {
            std::lock_guard lk(own);
            other = std::thread([&] { first = poll(0); });
            inside.wait();
            seen = poll(0);
        }
        other.join();
        check(seen == 0, "locks: the busy poll hides the kept A and the undecided B and X (0x%x)", seen);
        check(first == (kB | kX) && poll(0) == (kB | kX), "locks: then A stays the mod's (0x%x)", first);
    } else if (which == 3) {
        // the controller is unplugged while the mod is busy with its press; the game polls that slot only once then
        set(kA);
        mod.then = [&] {
            inside.set();
            go.wait();
        };
        other = std::thread([&] { first = poll(0); });
        inside.wait();
        plug(0);
        seen = poll(0);
        go.set();
        other.join();
        check(seen == -1 && took() == Lines{a_down, a_up} && !state(0).connected && !state(0).buttons,
              "locks: unplugged meanwhile: A is let go once the mod is done, without another poll");
        plug(1);
        check(poll(0) == kA && took() == Lines{a_down} && state(0).connected, "locks: and it can come back");
    } else if (which == 6) {
        // the mod polls its controller itself, then another thread polls before the handler returns
        set(kA);
        int nested = -2;
        mod.then = [&] {
            nested = poll(0);
            inside.set();
            go.wait();
        };
        other = std::thread([&] { first = poll(0); });
        inside.wait();
        seen = poll(0);
        go.set();
        other.join();
        check(nested >= 0 && took() == Lines{a_down}, "locks: the mod's own poll in its handler is no second press");
        check(seen == 0 && first == kA, "locks: another thread does not see A before the mod decided (0x%x, 0x%x)", seen, first);
    } else if (which == 7) {
        // Kiln's menu opens and closes while the mod is busy with B: A, held since before, was the game's until then
        set(kA), poll(0), took();
        set(kA | kB);
        mod.then = [&] {
            inside.set();
            go.wait();
        };
        other = std::thread([&] { first = poll(0); });
        inside.wait();
        const int play = poll(0);
        kui::g_menu_open = true;
        const int menu = poll(0);
        kui::g_menu_open = false;
        seen = poll(0);
        go.set();
        other.join();
        check(play == kA && menu == 0, "locks: A is the game's in play, nothing is in Kiln's menu (0x%x, 0x%x)", play, menu);
        check(seen == 0, "locks: A, held since Kiln's menu had the input, stays hidden (0x%x)", seen);
        check(first == 0 && poll(0) == 0 && took() == Lines{b_down}, "locks: also once the mod is done (0x%x)", first);
        set(0), poll(0), set(kA);
        check(poll(0) == kA, "locks: and the next press of A is the game's");
    } else if (which == 8) {
        // unplugged and plugged again while the mod is busy: let go once the mod is done, then pressed again
        set(kA);
        mod.then = [&] {
            inside.set();
            go.wait();
        };
        other = std::thread([&] { first = poll(0); });
        inside.wait();
        plug(0);
        poll(0);
        plug(1);
        seen = poll(0);
        go.set();
        other.join();
        check(seen == 0 && took() == Lines{a_down, a_up}, "locks: back meanwhile: A waits (0x%x), and was let go once", seen);
        check(poll(0) == kA && took() == Lines{a_down} && state(0).connected, "locks: then it is a press again");
    } else if (which == 9) {
        // unplugged and plugged again while the mod is busy with the first of two presses, then the mod polls that
        // controller itself: it is let go after the second press, never before it
        set(kA | kB);
        int nested = -2;
        mod.then = [&] {
            inside.set();
            go.wait();
            nested = poll(0);
        };
        other = std::thread([&] { first = poll(0); });
        inside.wait();
        plug(0);
        poll(0);
        plug(1);
        go.set();
        other.join();
        check(nested >= 0 && took() == Lines{a_down, b_down, a_up, b_up}, "locks: back meanwhile: two presses, then their releases");
        set(0), poll(0);
        check(took().empty(), "locks: and nothing is left down");
    } else {
        // a wired DualSense has controller 0, A down; an XInput controller takes it on another thread
        plug(0), poll(0);
        PadGame g;
        g.read({});
        kui::own_world_poll();  // the game's UI frame
        g.read({});
        g.read({kCross});
        check(took() == Lines{a_down} && state(0).connected, "locks: a DualSense at controller 0");
        std::mutex own;
        plug(1);
        mod.then = [&] {
            inside.set();
            std::lock_guard lk(own);
        };
        {
            std::lock_guard lk(own);
            other = std::thread([&] { first = poll(0); });
            inside.wait();
            if (which == 4) g.read({}, DIERR_INPUTLOST);
            else seen = static_cast<int>(g.read({kCross, kCircle}));
        }
        other.join();
        check(took() == Lines{a_up} && first == 0 && state(0).connected && !state(0).buttons,
              "locks: A is let go once, and XInput has controller 0");
        if (which == 5) check(seen == kA, "locks: read meanwhile: A stays the game's, B is not decided yet (%d)", seen);
        check(g.read({kCross, kCircle}) == static_cast<uint32_t>(kA | kB) && took().empty() && state(1).connected,
              "locks: the DualSense goes on as controller 1, what is down there is no press");
    }
    set(0), second(-1);
    kui::keys_unsubscribe(kh);
}

// ---- kiln.ui.input shares (input_share.cpp, since 1.0.0): the game's mouse and keys, and every end of a share ----
std::vector<std::string> g_share_ends;  // "<handle> <why>"
void KILN_CALL share_ended(KilnHandle h, uint32_t why, void*) {
    g_share_ends.push_back(std::to_string(h) + " " + std::to_string(why));
}
void KILN_CALL share_ended_faulting(KilnHandle, uint32_t, void*) {
    volatile int* null = nullptr;
    *null = 0;
}
KilnTickFn g_share_tick = nullptr;  // the client world's Pre tick input_share.cpp subscribes (its death watch)
KilnResult KILN_CALL fake_world_tick(KilnOwner, uint32_t kind, int32_t phase, KilnTickFn fn, void*, KilnHandle* out) {
    if (kind == KILN_WORLD_CLIENT && phase == KILN_TICK_PRE) g_share_tick = fn;
    *out = 4242;
    return KILN_OK;
}
uint16_t g_health = 100;
KilnEntity KILN_CALL fake_local_player() { return 7; }
uint32_t KILN_CALL fake_side() { return KILN_SIDE_CLIENT; }
KilnResult KILN_CALL fake_scan(const KilnEntity*, uint32_t, uint32_t, KilnPlayerSnapshot* out) {
    out->has_vitals = 1;
    out->health_max = 100;
    out->health = g_health;
    return KILN_OK;
}
KilnPlayerStateApi g_fake_players{};
KilnClientGameInputApi g_fake_game_input{};
bool g_has_game_input = false;
KilnResult KILN_CALL fake_movement(KilnGameInputMovement*) { return KILN_OK; }
int g_share_asks = 0;  // lookups of what only a share needs
const void* KILN_CALL share_service(KilnStr name, uint32_t) {
    const std::string n(name.ptr, name.len);
    if (n == KILN_PLAYERSTATE_SERVICE || n == KILN_CLIENT_GAME_INPUT_SERVICE) ++g_share_asks;
    if (n == KILN_CLIENT_SERVICE) return &g_fake_client;
    if (n == KILN_PLAYERSTATE_SERVICE) return &g_fake_players;
    if (n == KILN_CLIENT_GAME_INPUT_SERVICE && g_has_game_input) return &g_fake_game_input;
    return nullptr;
}
void screen(uint8_t ui_state, uint8_t hud) {
    kui::g_test_screen = {};
    kui::g_test_screen.size = sizeof(KilnUiScreen);
    kui::g_test_screen.available = 1;
    kui::g_test_screen.ui_state = ui_state;
    kui::g_test_screen.hud_screen = hud;
    kui::share_frame(kui::g_test_screen);  // as game.cpp's UI frame does
}
void playing() { screen(KILN_UI_STATE_PLAY, 1); }
KilnHandle take(uint32_t what, float look = 0, KilnUiShareEndFn end = &share_ended, KilnOwner owner = 61) {
    KilnUiShare s{};
    s.size = sizeof s;
    s.what = what;
    s.mouse_look = look;
    s.why = {"test", 4};
    KilnHandle h = 0;
    const KilnResult rc = kui::input_table()->share_take(owner, &s, end, nullptr, &h);
    if (rc != KILN_OK) check(false, "share: take %x refused (%d)", what, rc);
    return h;
}
bool ended_once(KilnHandle h, uint32_t why) {
    const bool ok = g_share_ends == std::vector<std::string>{std::to_string(h) + " " + std::to_string(why)};
    g_share_ends.clear();
    return ok;
}
uint32_t live_shares() {
    uint32_t n = 99;
    kui::input_table()->share_list(nullptr, 0, 0, &n);
    return n;
}
// what the game gets of one mouse motion of 6, -4 and one of the left button's press and release
std::vector<std::string> motion_and_click() {
    return run([] {
        send(WM_INPUT, RIM_INPUT, raw_mouse(0, 6, -4));
        send(WM_INPUT, RIM_INPUT, raw_mouse(RI_MOUSE_LEFT_BUTTON_DOWN));
        send(WM_INPUT, RIM_INPUT, raw_mouse(RI_MOUSE_LEFT_BUTTON_UP));
    }, nullptr).game;
}
std::vector<std::string> escape_key() {  // as a real key: its raw record, then its window message
    return run([] {
        send(WM_INPUT, RIM_INPUT, raw_key(0x01, RI_KEY_MAKE, VK_ESCAPE));
        send(WM_KEYDOWN, VK_ESCAPE, key_l(0x01, false, false));
        send(WM_INPUT, RIM_INPUT, raw_key(0x01, RI_KEY_BREAK, VK_ESCAPE));
        send(WM_KEYUP, VK_ESCAPE, key_l(0x01, false, true));
    }, nullptr).game;
}

KilnApi share_setup() {  // the fake services shares need; returns what was there
    g_fake_client.header = {sizeof g_fake_client, KILN_CLIENT_VERSION};
    g_fake_client.state = &fake_client_state;
    g_fake_players.header = {sizeof g_fake_players, 1};
    g_fake_players.scan = &fake_scan;
    g_fake_players.local_player = &fake_local_player;
    const KilnApi before = g_fake_api;
    g_fake_api.side = &fake_side;
    g_fake_api.service = &share_service;
    g_fake_api.subscribe_world_tick = &fake_world_tick;
    kui::g_api = &g_fake_api;
    g_share_ends.clear();
    fresh();
    playing();
    return before;
}
void share_teardown(const KilnApi& before) {
    g_fake_api = before;
    kui::g_api = nullptr;
    fresh();
}

void input_shares() {
    const KilnApi before = share_setup();
    // nothing of the shares runs until a mod takes one (no share was taken in this process before)
    kui::g_hud_asks = g_share_asks = 0;
    g_share_tick = nullptr;
    screen(KILN_UI_STATE_PLAY, 5);
    playing();
    motion_and_click();
    escape_key();
    check(!kui::g_hud_asks && !g_share_asks && !g_share_tick,
          "share: none taken: a frame, the mouse and Escape ask nothing (%d screen reads, %d lookups)", kui::g_hud_asks, g_share_asks);
    const std::vector<std::string> as_it_is = motion_and_click(), esc_as_it_is = escape_key();
    check(as_it_is.size() == 3 && esc_as_it_is.size() == 4, "share: with none, the game gets the mouse and Escape:%s",
          join(as_it_is).c_str());

    // mouse look held, halved, given back: only the motion changes
    KilnHandle h = take(KILN_UI_SHARE_MOUSE_LOOK, 0);
    std::vector<std::string> got = motion_and_click();
    check(got.size() == 3 && got[0] == "00ff mouse 0 0 0 0" && got[1] == as_it_is[1] && got[2] == as_it_is[2],
          "share: mouse look 0 holds the camera, the buttons pass:%s", join(got).c_str());
    KilnUiShare half{};
    half.size = sizeof half;
    half.what = KILN_UI_SHARE_MOUSE_LOOK;
    half.mouse_look = 0.5f;
    check(kui::input_table()->share_set(h, &half) == KILN_OK, "share: set");
    got = motion_and_click();
    check(got.size() == 3 && got[0] == "00ff mouse 0 3 -2 0", "share: mouse look 0.5 halves it:%s", join(got).c_str());
    check(kui::input_table()->share_end(h) == KILN_OK && kui::input_table()->share_end(h) == KILN_ERR_NOT_FOUND &&
              motion_and_click() == as_it_is && g_share_ends.empty(),
          "share: given back, the game's mouse is as before, no end function for the owner's own end");

    // the mouse as a panel's: nothing of it reaches the game; keys do; Escape ends it and stays out of the game
    h = take(KILN_UI_SHARE_MOUSE);
    got = motion_and_click();
    check(got == std::vector<std::string>{as_it_is[2]},  // a release always passes, so that nothing stays held
          "share: a panel's mouse does not reach the game:%s", join(got).c_str());
    got = run([] {
        send(WM_KEYDOWN, 'W', key_l(0x11, false, false));
        send(WM_KEYUP, 'W', key_l(0x11, false, true));
    }, nullptr).game;
    check(got.size() == 2, "share: the keys stay the game's:%s", join(got).c_str());
    got = run([] {
        send(WM_INPUT, RIM_INPUT, raw_mouse(RI_MOUSE_RIGHT_BUTTON_UP, 7, 2));                               // held since before
        send(WM_INPUT, RIM_INPUT, raw_mouse(RI_MOUSE_LEFT_BUTTON_DOWN | RI_MOUSE_LEFT_BUTTON_UP, 1, 1));  // the panel's own click
    }, nullptr).game;
    check(got == std::vector<std::string>{"00ff mouse 8 0 0 0"},
          "share: a button let go while the mouse moves: the game gets the release, not the motion:%s", join(got).c_str());
    got = escape_key();
    check(got.empty() && ended_once(h, KILN_UI_SHARE_END_ESCAPE) && !live_shares(),
          "share: Escape ends the panel, the game gets neither press nor release:%s", join(got).c_str());
    check(motion_and_click() == as_it_is && escape_key() == esc_as_it_is, "share: after it, mouse and Escape are the game's");

    // every other end gives the mouse back
    h = take(KILN_UI_SHARE_MOUSE);
    send(WM_KILLFOCUS, 0, 0);
    send(WM_SETFOCUS, 0, 0);
    check(ended_once(h, KILN_UI_SHARE_END_FOCUS) && motion_and_click() == as_it_is, "share: focus lost");

    h = take(KILN_UI_SHARE_MOUSE_LOOK);
    ++g_generation;
    playing();
    check(ended_once(h, KILN_UI_SHARE_END_WORLD) && motion_and_click() == as_it_is, "share: the player left the world");

    h = take(KILN_UI_SHARE_MOUSE_LOOK);
    screen(KILN_UI_STATE_PREGAME, 0);  // no world up
    check(ended_once(h, KILN_UI_SHARE_END_WORLD), "share: back to the main menu");
    playing();

    h = take(KILN_UI_SHARE_MOUSE);
    screen(KILN_UI_STATE_PLAY, 5);  // the game opens its map
    check(ended_once(h, KILN_UI_SHARE_END_SCREEN) && motion_and_click() == as_it_is, "share: the game's own screen ends a panel");
    playing();

    h = take(KILN_UI_SHARE_MOUSE_LOOK);
    screen(KILN_UI_STATE_PLAY, 5);
    check(g_share_ends.empty() && motion_and_click() == as_it_is, "share: a filter is suspended on the game's screens");
    playing();
    got = motion_and_click();
    check(got[0] == "00ff mouse 0 0 0 0", "share: ... and applies again in play:%s", join(got).c_str());

    check(g_share_tick != nullptr, "share: the client world's tick is watched for the player's death");
    if (g_share_tick) g_share_tick(nullptr, nullptr);
    check(g_share_ends.empty(), "share: alive");
    g_health = 0;
    if (g_share_tick) g_share_tick(nullptr, nullptr);
    g_health = 100;
    check(ended_once(h, KILN_UI_SHARE_END_DEATH) && motion_and_click() == as_it_is, "share: the player died");

    take(KILN_UI_SHARE_MOUSE, 0, &share_ended_faulting);
    send(WM_KILLFOCUS, 0, 0);
    send(WM_SETFOCUS, 0, 0);
    check(!live_shares() && motion_and_click() == as_it_is, "share: an end function that faults: the share is over all the same");

    take(KILN_UI_SHARE_MOUSE, 0, &share_ended, 63);
    kui::share_owner_retired(63);
    check(!live_shares() && g_share_ends.empty() && motion_and_click() == as_it_is, "share: its mod unloaded");

    const KilnHandle first = take(KILN_UI_SHARE_MOUSE_LOOK, 0, &share_ended, 61);
    const KilnHandle second = take(KILN_UI_SHARE_MOUSE_LOOK, 1, &share_ended, 62);
    check(motion_and_click() == as_it_is, "share: two owners, the newer one decides");
    KilnUiShareInfo info[4] = {};
    uint32_t n = 0;
    check(kui::input_table()->share_list(info, sizeof info[0], 4, &n) == KILN_OK && n == 2 && info[0].handle == first &&
              info[0].owner == 61 && info[0].deciding == 0 && info[1].handle == second &&
              info[1].deciding == KILN_UI_SHARE_MOUSE_LOOK && std::string(info[1].why) == "test",
          "share: the list says who holds what and who decides");
    kui::input_table()->share_end(second);
    got = motion_and_click();
    check(got[0] == "00ff mouse 0 0 0 0", "share: ... and the older one decides again:%s", join(got).c_str());
    kui::input_table()->share_end(first);
    check(!live_shares() && motion_and_click() == as_it_is, "share: all given back");
    share_teardown(before);
}

// End functions against share_end, a mod's unload and other threads: none starts after either returned, and only a caller
// that ends the very share waits.
KilnHandle g_share_peer = 0;  // what the next end function ends itself
void KILN_CALL share_ended_closing(KilnHandle h, uint32_t why, void* user) {
    share_ended(h, why, user);
    if (const KilnHandle peer = std::exchange(g_share_peer, 0)) kui::input_table()->share_end(peer);
}
void KILN_CALL share_ended_retiring(KilnHandle h, uint32_t why, void* user) {
    share_ended(h, why, user);
    kui::share_owner_retired(64);
}
HANDLE g_share_inside = nullptr, g_share_go_on = nullptr;
std::atomic<int> g_share_waited{0};  // 1: the other thread went on meanwhile, 2: it did not within two seconds
void KILN_CALL share_ended_waiting(KilnHandle h, uint32_t why, void* user) {
    share_ended(h, why, user);
    SetEvent(g_share_inside);
    g_share_waited = WaitForSingleObject(g_share_go_on, 2000) == WAIT_OBJECT_0 ? 1 : 2;
}
std::atomic<bool> g_share_over{false};
void KILN_CALL share_ended_slowly(KilnHandle h, uint32_t why, void* user) {
    share_ended(h, why, user);
    SetEvent(g_share_inside);
    Sleep(200);
    g_share_over = true;
}
void share_end_calls() {
    const KilnApi before = share_setup();
    const auto focus = [] {
        send(WM_KILLFOCUS, 0, 0);
        send(WM_SETFOCUS, 0, 0);
    };
    KilnHandle h = take(KILN_UI_SHARE_MOUSE_LOOK, 0, &share_ended_closing);
    g_share_peer = take(KILN_UI_SHARE_MOUSE_LOOK);
    focus();
    check(ended_once(h, KILN_UI_SHARE_END_FOCUS) && !live_shares(), "share ends: one that an end function ended is not called after it");

    h = take(KILN_UI_SHARE_MOUSE_LOOK, 0, &share_ended_retiring);
    take(KILN_UI_SHARE_MOUSE_LOOK, 0, &share_ended, 64);
    focus();
    check(ended_once(h, KILN_UI_SHARE_END_FOCUS) && !live_shares(), "share ends: nor one whose mod went meanwhile");

    g_share_inside = CreateEventW(nullptr, FALSE, FALSE, nullptr);
    g_share_go_on = CreateEventW(nullptr, FALSE, FALSE, nullptr);
    const KilnHandle other = take(KILN_UI_SHARE_MOUSE_LOOK);
    h = take(KILN_UI_SHARE_MOUSE, 0, &share_ended_waiting);
    std::thread ends_other([&] {
        WaitForSingleObject(g_share_inside, INFINITE);
        kui::input_table()->share_end(other);
        kui::share_owner_retired(64);
        SetEvent(g_share_go_on);
    });
    escape_key();
    ends_other.join();
    check(g_share_waited == 1 && ended_once(h, KILN_UI_SHARE_END_ESCAPE) && !live_shares(),
          "share ends: another share's end and an unload do not wait for a mod's end function (%d)", g_share_waited.load());

    h = take(KILN_UI_SHARE_MOUSE, 0, &share_ended_slowly);
    bool over = false;
    KilnResult rc = KILN_OK;
    std::thread ends_it([&] {
        WaitForSingleObject(g_share_inside, INFINITE);
        rc = kui::input_table()->share_end(h);
        over = g_share_over;
    });
    escape_key();
    ends_it.join();
    check(over && rc == KILN_ERR_NOT_FOUND && ended_once(h, KILN_UI_SHARE_END_ESCAPE),
          "share ends: ending the share whose end function runs waits for it");
    CloseHandle(g_share_inside);
    CloseHandle(g_share_go_on);
    share_teardown(before);
}

// The movement input's share: kiln.client.game_input writes it, kiln.ui.input says whose it is.
void movement_shares() {
    const KilnApi before = share_setup();
    const KilnUiInputApi* t = kui::input_table();
    KilnUiShare s{};
    s.size = sizeof s;
    s.what = KILN_UI_SHARE_MOVEMENT;
    s.move_x = 0.5f;
    s.move_y = -1.0f;
    KilnHandle h = 0;
    float xy[2] = {};
    g_has_game_input = false;
    check(t->share_take(61, &s, &share_ended, nullptr, &h) == KILN_ERR_UNAVAILABLE && !h,
          "share: movement without kiln.client.game_input is refused");
    g_fake_game_input.header = {sizeof g_fake_game_input, KILN_CLIENT_GAME_INPUT_VERSION};
    g_fake_game_input.movement = &fake_movement;
    g_has_game_input = true;
    check(t->share_movement(xy) == KILN_ERR_NOT_FOUND && t->share_take(61, &s, &share_ended, nullptr, &h) == KILN_OK && h,
          "share: movement taken");
    check(t->share_movement(xy) == KILN_OK && xy[0] == 0.5f && xy[1] == -1.0f, "share: the movement kiln.client.game_input writes");
    screen(KILN_UI_STATE_PLAY, 5);
    check(t->share_movement(xy) == KILN_ERR_NOT_FOUND, "share: none while a game screen is open");
    playing();
    check(t->share_movement(xy) == KILN_OK, "share: back in play");
    t->share_end(h);
    check(t->share_movement(xy) == KILN_ERR_NOT_FOUND && !live_shares(), "share: given back");
    g_has_game_input = false;
    share_teardown(before);
}

// The pads' shares through the hooked XInput export (after pad_back_in_menu: the hooks are in, this exe's fake
// xinput1_4.dll loaded).
void pad_shares() {
    HMODULE m = GetModuleHandleW(L"xinput1_4.dll");
    auto set = m ? reinterpret_cast<void(WINAPI*)(WORD)>(GetProcAddress(m, "KilnFakeXInputSet")) : nullptr;
    auto plug = m ? reinterpret_cast<void(WINAPI*)(LONG)>(GetProcAddress(m, "KilnFakeXInputConnected")) : nullptr;
    const auto ex = m ? reinterpret_cast<XPollFn>(GetProcAddress(m, MAKEINTRESOURCEA(100))) : nullptr;
    check(set && plug && ex, "share pad: the test's xinput1_4.dll is loaded");
    if (!set || !plug || !ex) return;
    const KilnApi before = share_setup();
    constexpr WORD kStart = 0x0010, kA = 0x1000, kB = 0x2000;
    auto read = [&] {
        XPad p{};
        ex(0, &p);
        return p;
    };
    set(0);
    read();
    set(kA);
    XPad p = read();
    check(p.buttons == kA && !p.lx && !p.ly && !p.rt, "share pad: with none, as it is");

    KilnHandle h = take(KILN_UI_SHARE_LEFT_STICK | KILN_UI_SHARE_RIGHT_TRIGGER);
    KilnUiShare values{};
    values.size = sizeof values;
    values.what = KILN_UI_SHARE_LEFT_STICK | KILN_UI_SHARE_RIGHT_TRIGGER;
    values.left_x = -1;
    values.left_y = 1;
    values.right_trigger = 1;
    check(kui::input_table()->share_set(h, &values) == KILN_OK, "share pad: set");
    p = read();
    check(p.buttons == kA && p.lx == -32767 && p.ly == 32767 && p.rt == 255 && !p.rx && !p.lt,
          "share pad: the mod's stick and trigger, the buttons as they are (%d %d %u)", p.lx, p.ly, p.rt);
    screen(KILN_UI_STATE_PLAY, 5);
    p = read();
    check(!p.lx && !p.rt, "share pad: suspended on a game screen");
    playing();
    check(kui::input_table()->share_end(h) == KILN_OK, "share pad: given back");
    p = read();
    check(!p.lx && !p.ly && !p.rt && p.buttons == kA, "share pad: as it is again");
    set(0);
    read();

    h = take(KILN_UI_SHARE_PAD);
    const size_t keys = kui::g_kiln_keys.size();
    set(kA | kB);
    p = read();
    check(!p.buttons && !escapes(keys), "share pad: the whole pad: idle for the game, B is not Escape");
    kui::input_table()->share_end(h);
    check(!read().buttons, "share pad: given back with A and B held: still not the game's");
    set(0);
    read();
    set(kA);
    check(read().buttons == kA, "share pad: the next A is the game's");
    set(0);
    read();

    h = take(KILN_UI_SHARE_PAD);
    set(kStart);
    check(!read().buttons && g_share_ends.empty(), "share pad: Menu down");
    Sleep(1100);
    check(!read().buttons && ended_once(h, KILN_UI_SHARE_END_MENU_HELD) && !live_shares(),
          "share pad: Menu held for a second ends the panel");
    check(!read().buttons, "share pad: ... and the held Menu stays from the game");
    set(0);
    read();
    set(kStart);
    check(read().buttons == kStart, "share pad: the next Menu is the game's");
    set(0);
    read();

    h = take(KILN_UI_SHARE_PAD);
    set(kStart);
    read();
    plug(0);
    read();
    Sleep(1100);
    plug(1);
    check(!read().buttons && g_share_ends.empty(), "share pad: Menu down as the pad was pulled does not count while it is out");
    kui::input_table()->share_end(h);
    set(0);
    read();
    share_teardown(before);
}

// A fake Kiln core for game_triggers.cpp: the feature, the settings offset, the tap, and kiln.client.
struct TapCore {
    bool feature = true;
    KilnResult answer = KILN_OK;
    KilnGameTapFn fn = nullptr;  // null: no tap is installed
    void* user = nullptr;
    int installs = 0;
} g_tap;
KilnGateFunctionsApi g_tap_functions{};
uint32_t KILN_CALL tap_core_state(uint32_t, uint32_t) { return KILN_GF_STATE_RESOLVED; }
KilnResult KILN_CALL tap_core_subscribe(KilnOwner, const KilnGameFuncTapDesc*, KilnGameTapFn fn, void* user, KilnHandle* out) {
    if (g_tap.answer != KILN_OK) return g_tap.answer;
    ++g_tap.installs;
    g_tap.fn = fn, g_tap.user = user, *out = 77;
    return KILN_OK;
}
KilnResult KILN_CALL tap_core_unsubscribe(KilnHandle) { return g_tap.fn = nullptr, KILN_OK; }
bool KILN_CALL tap_core_feature(KilnStr name) {
    return g_tap.feature && std::string(name.ptr, name.len) == "ui.pad_triggers.game";
}
KilnResult KILN_CALL tap_core_constant(KilnStr name, int64_t* out) {
    *out = 0xD0;
    return std::string(name.ptr, name.len) == "triggers/settings.strength" ? KILN_OK : KILN_ERR_NOT_FOUND;
}
const void* KILN_CALL tap_core_service(KilnStr name, uint32_t version) {
    return std::string(name.ptr, name.len) == KILN_GATE_FUNCTIONS_SERVICE ? &g_tap_functions : fake_service(name, version);
}

// The effect the game requests, read through the public table ("game-triggers"). The tap must be installed only while there
// is a listener.
void game_triggers() {
    g_fake_client.header = {sizeof g_fake_client, KILN_CLIENT_VERSION};
    g_fake_client.state = &fake_client_state;
    g_tap_functions.header = {sizeof g_tap_functions, KILN_GATE_FUNCTIONS_VERSION};
    g_tap_functions.tap_state = &tap_core_state;
    g_tap_functions.subscribe_tap = &tap_core_subscribe;
    g_tap_functions.unsubscribe = &tap_core_unsubscribe;
    g_fake_api = {};
    g_fake_api.size = sizeof g_fake_api;
    g_fake_api.service = &tap_core_service;
    g_fake_api.feature = &tap_core_feature;
    g_fake_api.constant = &tap_core_constant;
    kui::g_api = &g_fake_api;
    const KilnUiInputApi* t = kui::input_table();
    uint8_t settings[0x100] = {};
    settings[0xD0] = 1;
    // one step of the world with a request for `effect`. The game sets only the low byte of rbx, so the rest is noise.
    const auto step = [&](uint8_t effect) {
        ++g_client_steps;
        KilnRegisters regs{};
        regs.rbx = 0xABCDEF00u | effect;
        regs.rdi = reinterpret_cast<uintptr_t>(settings);
        if (g_tap.fn) g_tap.fn(&regs, 0, g_tap.user);
        kui::own_world_poll();
    };
    struct Item {
        KilnUiGameTrigger t;
        uint64_t beyond;  // makes item_size larger than Kiln's record; Kiln must not write here
    } got[8];
    const auto read = [&](uint64_t after) {
        uint32_t n = 0;
        std::memset(got, 0xEE, sizeof got);
        return t->game_trigger_read(after, &got[0].t, sizeof got[0], 8, &n) == KILN_OK ? n : ~0u;
    };

    KilnHandle a = 0, b = 0;
    g_tap.feature = false;
    kui::own_world_poll();
    check(!g_tap.fn && !g_tap.installs, "game triggers: idle without a listener");
    check(t->game_trigger_listen(701, &a) == KILN_ERR_UNAVAILABLE && !g_tap.installs, "game triggers: no feature: no tap");
    g_tap.feature = true, g_tap.answer = KILN_ERR_UNAVAILABLE;
    check(t->game_trigger_listen(701, &a) == KILN_ERR_UNAVAILABLE && !a, "game triggers: the tap can't be installed: UNAVAILABLE");
    g_tap.answer = KILN_OK;
    check(t->game_trigger_listen(701, &a) == KILN_OK && a && g_tap.fn, "game triggers: the first listener installs the tap");
    check(t->game_trigger_listen(702, &b) == KILN_OK && b != a && g_tap.installs == 1, "game triggers: the second one uses it too");
    step(5);
    step(5);
    check(read(0) == 1 && got[0].t.size == sizeof(KilnUiGameTrigger) && got[0].t.effect == 5 && got[0].t.setting == 1 &&
              got[0].t.flags == 0 && got[0].beyond == 0xEEEEEEEEEEEEEEEEull,
          "game triggers: a held effect is one change, with the player's setting");
    const uint64_t first = got[0].t.seq;
    settings[0xD0] = 0;
    step(5);
    check(read(first) == 1 && got[0].t.effect == 5 && got[0].t.setting == 0, "game triggers: the setting changes");
    check(t->game_trigger_unlisten(a) == KILN_OK && t->game_trigger_unlisten(a) == KILN_ERR_NOT_FOUND, "game triggers: unlisten, once");
    kui::own_world_poll();
    check(g_tap.fn != nullptr, "game triggers: the tap stays for the other listener");
    kui::owner_retiring(702, nullptr);
    kui::own_world_poll();
    check(!g_tap.fn && t->game_trigger_unlisten(b) == KILN_ERR_NOT_FOUND, "game triggers: its owner retired: the tap is out");
    check(t->game_trigger_listen(702, &b) == KILN_ERR_REVOKED && !g_tap.fn, "game triggers: a retired owner can't listen");
    check(read(first + 1) == 1 && got[0].t.effect == 0, "game triggers: nobody listens: the effect ended");
    check(t->game_trigger_listen(701, &a) == KILN_OK && g_tap.fn && g_tap.installs == 2, "game triggers: listen again");
    step(7);
    check(read(first + 2) == 1 && got[0].t.effect == 7, "game triggers: and the next effect comes");
    g_client_steps += 2;  // steps without a request
    kui::own_world_poll();
    check(read(first + 3) == 1 && got[0].t.effect == 0, "game triggers: two steps without a request end the effect");
    // the last listener leaves and another one comes before the next frame: the tap stays
    check(t->game_trigger_unlisten(a) == KILN_OK && t->game_trigger_listen(701, &a) == KILN_OK, "game triggers: leave and come back");
    kui::own_world_poll();
    check(g_tap.fn && g_tap.installs == 2, "game triggers: the tap did not go out in between");
    step(4);
    ++g_generation;
    kui::own_world_poll();
    check(read(first + 5) == 1 && !got[0].t.effect, "game triggers: the world ended, even without a step");
    check(read(UINT64_MAX) == 0, "game triggers: a cursor beyond the latest change never replays history");
    step(4);
    check(read(first + 6) == 1 && got[0].t.effect == 4, "game triggers: same request in a new world is fresh");
    t->game_trigger_unlisten(a);
    kui::own_world_poll();
    check(!g_tap.fn, "game triggers: out after the last one");
    kui::g_api = nullptr;
}

int main(int argc, char** argv) {
    if (!patch_import("GetRawInputData", reinterpret_cast<void*>(&fake_raw), reinterpret_cast<void**>(&g_real_raw))) {
        std::printf("FAIL this exe imports no GetRawInputData to stand in for\n");
        return 1;
    }
    void* real_async = nullptr;  // input.cpp settles held keys with it when the focus comes back
    g_async_patched = patch_import("GetAsyncKeyState", reinterpret_cast<void*>(&fake_async_key_state), &real_async);
    WNDCLASSW wc{};
    wc.lpfnWndProc = &game_proc;
    wc.hInstance = GetModuleHandleW(nullptr);
    wc.lpszClassName = L"KilnWindowInputGame";
    RegisterClassW(&wc);
    // Message-only: no display needed, nothing reaches a desktop.
    g_win = CreateWindowExW(0, wc.lpszClassName, L"window input", 0, 0, 0, 0, 0, HWND_MESSAGE, nullptr, wc.hInstance, nullptr);
    check(g_win && !IsWindowVisible(g_win), "message-only window %p", static_cast<void*>(g_win));
    kui::input_attach(g_win);
    check(kui::input_attached(), "Kiln's window procedure is on the window");
    const RAWINPUTDEVICE keyboard{1, 6, 0, nullptr};
    check(RegisterRawInputDevices(&keyboard, 1, sizeof keyboard), "raw keyboard registered");

    if (argc == 2 && std::strcmp(argv[1], "pad-order") == 0) {
        pad_hook_order();
        DestroyWindow(g_win);
        std::printf("pad_order: %d checks, %d failed\n", g_checks, g_fails);
        return g_fails ? 1 : 0;
    }
    if (argc == 2 && std::strcmp(argv[1], "pad-rumble") == 0) {
        pad_rumble();
        DestroyWindow(g_win);
        std::printf("pad_rumble: %d checks, %d failed\n", g_checks, g_fails);
        return g_fails ? 1 : 0;
    }
    if (argc == 2 && std::strcmp(argv[1], "game-triggers") == 0) {
        game_triggers();
        DestroyWindow(g_win);
        std::printf("game_triggers: %d checks, %d failed\n", g_checks, g_fails);
        return g_fails ? 1 : 0;
    }
    if (argc == 2 && std::strcmp(argv[1], "pad-dinput-off") == 0) {
        pad_dinput_off();
        std::printf("pad_dinput_off: %d checks, %d failed\n", g_checks, g_fails);
        return g_fails ? 1 : 0;
    }
    if (argc == 2 && std::strcmp(argv[1], "pad-dinput-fail") == 0) {
        pad_dinput_fail();
        std::printf("pad_dinput_fail: %d checks, %d failed\n", g_checks, g_fails);
        return g_fails ? 1 : 0;
    }
    if (argc == 3 && std::strcmp(argv[1], "pad-locks") == 0) {
        pad_locks(std::atoi(argv[2]));
        DestroyWindow(g_win);
        std::printf("pad_locks %s: %d checks, %d failed\n", argv[2], g_checks, g_fails);
        return g_fails ? 1 : 0;
    }
    if (argc == 2 && std::strcmp(argv[1], "pad-dinput") == 0) {
        pad_dinput();
        pad_dinput_hook();
        DestroyWindow(g_win);
        std::printf("pad_dinput: %d checks, %d failed\n", g_checks, g_fails);
        return g_fails ? 1 : 0;
    }
    if (argc == 2 && std::strcmp(argv[1], "pad-back") == 0) {
        synthetic_escape();
        pad_back_in_menu();
        pad_b_one_imgui_back();
        DestroyWindow(g_win);
        std::printf("pad_back: %d checks, %d failed\n", g_checks, g_fails);
        return g_fails ? 1 : 0;
    }

    same_for_game("play", &play_everything, kEverything);
    same_for_game("extended, repeated and double-click input", &play_edge_keys, kEdgeKeys);

    kui::g_menu_open = true;  // the Kiln menu: Kiln keeps presses, characters and clicks from the game
    same_for_game("menu open", &play_captured, kCaptured);
    const Run captured = run(&play_captured, nullptr);
    check(!contains(captured.game, "0100 ") && !contains(captured.game, "0201 "),
          "menu open: the game got no key press and no click (the records above were kept from it):%s", join(captured.game).c_str());
    kui::g_menu_open = false;
    kui::g_wheel_active = true;  // the radial wheel captures the same way
    same_for_game("wheel open", &play_captured, kCaptured);
    kui::g_wheel_active = false;

    kui::g_consume_vk = VK_INSERT;  // a key Kiln consumes (the menu key, a binding)
    same_for_game("consumed key", &play_consumed, kConsumed);
    const Run consumed = run(&play_consumed, nullptr);
    check(!contains(consumed.game, "0100 ") && contains(consumed.game, "0101 "),
          "consumed key: the game got its release only:%s", join(consumed.game).c_str());
    kui::g_consume_vk = 0;

    lifetime();
    raw_unregistered();
    held_focus_lost();
    queued_focus_return();
    press_rule_cases();
    nested_unsubscribe();
    recursive_unsubscribe();
    delivery_mutation();
    raw_boundaries();
    layout_scan_codes();

    const RAWINPUTDEVICE mouse{1, 2, 0, nullptr};  // the game registers raw mouse input too
    check(RegisterRawInputDevices(&mouse, 1, sizeof mouse), "raw mouse registered");
    // Kiln.Ui's key subscriber asks for mouse presses (subscribe_key_ex, KILN_UI_KEYS_MOUSE); its bindings are played by
    // dispatch_key's consume rule above.
    KeyLog kiln_ui;
    KilnHandle kiln_ui_h = 0;
    check(kui::keys_subscribe(10, &key_collect, &kiln_ui, KILN_UI_KEYS_MOUSE, &kiln_ui_h) == KILN_OK,
          "Kiln.Ui's key subscriber, with KILN_UI_KEYS_MOUSE");
    mouse_mixed_without_hook();
    owned_input_without_hook();
    kui::input_install_iat();  // as at the game's start: the game's import slots, GetRawInputData among them
    mouse_wheel_presses();
    mouse_wheel_small_deltas();
    mouse_wheel_bound();
    mouse_buttons();
    pointer_presses();
    late_client();
    owned_input();
    owner_retirement();
    synthetic_escape();
    pad_back_in_menu();
    owned_key_game_saw();
    input_shares();
    share_end_calls();
    movement_shares();
    pad_shares();
    mouse_captured();
    kui::keys_unsubscribe(kiln_ui_h);
    mouse_subscribers();
    mouse_key_names();
    replay_screen_opens();
    mod_sent_key_in_text_field();
    pad_a_that_opened_menu();
    pad_b_one_imgui_back();
    pad_wine_builtin_xinput();

    // Mouse4 Back capture, post-close release suppression, window-thread consume (no double ImGui event), and double-click.
    {
        fresh();
        ImGui::CreateContext();
        ImGui::GetIO().DisplaySize = ImVec2(1920, 1080);
        check(ImGui_ImplWin32_Init(g_win), "ImGui Win32 backend on Mouse4 Back capture test");

        // 1. Captured double-click handled on render thread (not consumed by window subscriber):
        //    ImGui receives two separate MouseX1 clicks (WM_XBUTTONDOWN and WM_XBUTTONDBLCLK) and the game gets zero
        //    messages/records even if the menu closes on press before UP arrives.
        kui::g_menu_open = true;
        kui::input_capture_changed();
        kui::input_replay();
        imgui_events_taken();
        kui::g_consume_vk = 0;
        Run dbl = run([] {
            send(WM_INPUT, RIM_INPUT, raw_mouse(RI_MOUSE_BUTTON_4_DOWN));
            send(WM_XBUTTONDOWN, MAKEWPARAM(MK_XBUTTON1, XBUTTON1), 0);
            send(WM_INPUT, RIM_INPUT, raw_mouse(RI_MOUSE_BUTTON_4_UP));
            send(WM_XBUTTONUP, MAKEWPARAM(0, XBUTTON1), 0);
            send(WM_INPUT, RIM_INPUT, raw_mouse(RI_MOUSE_BUTTON_4_DOWN));
            send(WM_XBUTTONDBLCLK, MAKEWPARAM(MK_XBUTTON1, XBUTTON1), 0);
            // Simulate Kiln closing on the second press before release arrives: cap flips to false mid-click.
            kui::g_menu_open = false;
            send(WM_INPUT, RIM_INPUT, raw_mouse(RI_MOUSE_BUTTON_4_UP));
            send(WM_XBUTTONUP, MAKEWPARAM(0, XBUTTON1), 0);
        }, nullptr);
        // Drain InputEventsQueue after replay: both WM_XBUTTONDOWN and WM_XBUTTONDBLCLK become Mouse4 presses.
        kui::input_replay();
        const int x1_presses = imgui_presses(3);
        imgui_events_taken();
        check(dbl.game.empty(),
              "Mouse4 Back double-click (even closing menu before release): zero presses or releases leak to game:%s",
              game_text(dbl).c_str());
        check(x1_presses == 2,
              "Mouse4 click + WM_XBUTTONDBLCLK feeds two distinct ImGui Mouse4 presses (got %d)", x1_presses);

        // 2. Window-thread capture consumer (e.g. PageKeys rebind taking Mouse4): kept press is NOT enqueued to ImGui.
        kui::g_menu_open = true;
        kui::input_capture_changed();
        kui::input_replay();
        imgui_events_taken();
        kui::g_consume_vk = VK_XBUTTON1;
        Run cap_consume = run([] {
            send(WM_INPUT, RIM_INPUT, raw_mouse(RI_MOUSE_BUTTON_4_DOWN));
            send(WM_XBUTTONDOWN, MAKEWPARAM(MK_XBUTTON1, XBUTTON1), 0);
            send(WM_INPUT, RIM_INPUT, raw_mouse(RI_MOUSE_BUTTON_4_UP));
            send(WM_XBUTTONUP, MAKEWPARAM(0, XBUTTON1), 0);
        }, nullptr);
        kui::input_replay();
        const int consumed_imgui = imgui_presses(3);
        imgui_events_taken();
        kui::g_consume_vk = 0;
        kui::g_menu_open = false;
        kui::input_capture_changed();
        kui::input_replay();
        imgui_events_taken();
        check(cap_consume.game.empty() && consumed_imgui == 0,
              "captured Mouse4 taken on window thread (PageKeys rebind): zero game leaks and zero ImGui presses (got %d)",
              consumed_imgui);

        // 3. Unconsumed in-play Mouse4 binding opening capture synchronously: game saw press, so release also reaches game,
        //    and its legacy WM_XBUTTONDOWN twin never fires Mouse4 Back in the menu even if capture changed mid-pair.
        bool opener_fired = false;
        KilnHandle opener_h = 0;
        check(kui::keys_subscribe(
                  77,
                  [](const KilnUiKey* k, void* u) -> bool {
                      if (k->vk == VK_XBUTTON1 && k->down && !k->captured) {
                          *static_cast<bool*>(u) = true;
                          kui::g_menu_open = true;
                      }
                      return false;  // unconsumed: game sees press
                  },
                  &opener_fired, KILN_UI_KEYS_MOUSE, &opener_h) == KILN_OK,
              "subscribe unconsumed in-play Mouse4 capture-opener");
        kui::g_menu_open = false;
        kui::input_capture_changed();
        Run opener = run([] {
            send(WM_INPUT, RIM_INPUT, raw_mouse(RI_MOUSE_BUTTON_4_DOWN));
            kui::input_capture_changed();  // simulate render thread noticing capture before WM_XBUTTONDOWN arrives
            send(WM_XBUTTONDOWN, MAKEWPARAM(MK_XBUTTON1, XBUTTON1), 0);
            send(WM_INPUT, RIM_INPUT, raw_mouse(RI_MOUSE_BUTTON_4_UP));
            send(WM_XBUTTONUP, MAKEWPARAM(0, XBUTTON1), 0);
        }, nullptr);
        kui::keys_unsubscribe(opener_h);
        kui::input_replay();
        const int opener_imgui = imgui_presses(3);
        imgui_events_taken();
        kui::g_menu_open = false;
        kui::input_capture_changed();
        kui::input_replay();
        imgui_events_taken();
        check(opener_fired && opener_imgui == 0 &&
                  opener.game == std::vector<std::string>{"00ff mouse 40 0 0 0", "00ff mouse 80 0 0 0", "020c 10000 0"},
              "unconsumed in-play Mouse4 opening capture keeps paired release passing to game and stays out of ImGui (imgui=%d):%s",
              opener_imgui, game_text(opener).c_str());

        // 4. Focus loss while Mouse4 is held during capture clears g_x1_hide_up; subsequent press works cleanly.
        kui::g_menu_open = true;
        kui::input_capture_changed();
        kui::input_replay();
        imgui_events_taken();
        Run focus_drop = run([] {
            send(WM_INPUT, RIM_INPUT, raw_mouse(RI_MOUSE_BUTTON_4_DOWN));
            send(WM_XBUTTONDOWN, MAKEWPARAM(MK_XBUTTON1, XBUTTON1), 0);
            send(WM_KILLFOCUS, 0, 0);
            kui::g_menu_open = false;
            send(WM_INPUT, RIM_INPUT, raw_mouse(RI_MOUSE_BUTTON_4_UP));
            send(WM_XBUTTONUP, MAKEWPARAM(0, XBUTTON1), 0);
            send(WM_SETFOCUS, 0, 0);
        }, nullptr);
        kui::input_capture_changed();
        kui::input_replay();
        imgui_events_taken();
        check(!contains(focus_drop.game, "020b ") && contains(focus_drop.game, "020c 10000 0"),
              "focus loss while Mouse4 held during capture clears g_x1_hide_up so later release is not trapped:%s",
              game_text(focus_drop).c_str());

        // 5. Rapid Mouse4 double-click closing capture on click 1 drops trickled click 2 on capture close/reopen.
        {
            ImGuiIO& io = ImGui::GetIO();
            io.IniFilename = nullptr;
            unsigned char* pixels = nullptr;
            int fw = 0, fh = 0;
            io.Fonts->GetTexDataAsRGBA32(&pixels, &fw, &fh);
            kui::g_menu_open = true;
            kui::input_capture_changed();
            run([] {
                send(WM_XBUTTONDOWN, MAKEWPARAM(MK_XBUTTON1, XBUTTON1), 0);
                send(WM_XBUTTONUP, MAKEWPARAM(0, XBUTTON1), 0);
                send(WM_XBUTTONDBLCLK, MAKEWPARAM(MK_XBUTTON1, XBUTTON1), 0);
                send(WM_XBUTTONUP, MAKEWPARAM(0, XBUTTON1), 0);
            }, nullptr);
            kui::input_replay();
            kui::input_new_frame(1920, 1080, [] {});
            io.DeltaTime = 1.0f / 60.0f;
            ImGui::NewFrame();
            const bool first_click = ImGui::IsKeyPressed(ImGuiKey_MouseX1, false);
            ImGui::EndFrame();
            // Simulate menu closing on click 1 and immediately reopening later without draining stale queue items.
            kui::g_menu_open = false;
            kui::input_capture_changed();
            kui::g_menu_open = true;
            kui::input_capture_changed();
            kui::input_replay();
            kui::input_new_frame(1920, 1080, [] {});
            io.DeltaTime = 1.0f / 60.0f;
            ImGui::NewFrame();
            const bool leaked_second = ImGui::IsKeyPressed(ImGuiKey_MouseX1, false);
            ImGui::EndFrame();
            kui::g_menu_open = false;
            kui::input_capture_changed();
            check(first_click && !leaked_second,
                  "rapid Mouse4 double-click closing menu drops trickled second click before next reopen (first=%d leaked=%d)",
                  first_click ? 1 : 0, leaked_second ? 1 : 0);
        }

        // 6. Mouse5 Forward capture, post-close release suppression, window-thread consume, closed-menu pass-through, and focus loss.
        {
            kui::g_menu_open = true;
            kui::input_capture_changed();
            kui::input_replay();
            imgui_events_taken();
            kui::g_consume_vk = 0;
            Run dbl5 = run([] {
                send(WM_INPUT, RIM_INPUT, raw_mouse(RI_MOUSE_BUTTON_5_DOWN));
                send(WM_XBUTTONDOWN, MAKEWPARAM(MK_XBUTTON2, XBUTTON2), 0);
                send(WM_INPUT, RIM_INPUT, raw_mouse(RI_MOUSE_BUTTON_5_UP));
                send(WM_XBUTTONUP, MAKEWPARAM(0, XBUTTON2), 0);
                send(WM_INPUT, RIM_INPUT, raw_mouse(RI_MOUSE_BUTTON_5_DOWN));
                send(WM_XBUTTONDBLCLK, MAKEWPARAM(MK_XBUTTON2, XBUTTON2), 0);
                // Capture ends before UP arrives: paired release still stays hidden from the game.
                kui::g_menu_open = false;
                send(WM_INPUT, RIM_INPUT, raw_mouse(RI_MOUSE_BUTTON_5_UP));
                send(WM_XBUTTONUP, MAKEWPARAM(0, XBUTTON2), 0);
            }, nullptr);
            kui::input_replay();
            const int x2_presses = imgui_presses(4);
            imgui_events_taken();
            check(dbl5.game.empty(),
                  "Mouse5 Forward double-click (even if capture ends before release): zero presses or releases leak to game:%s",
                  game_text(dbl5).c_str());
            check(x2_presses == 2,
                  "Mouse5 click + WM_XBUTTONDBLCLK feeds two distinct ImGui Mouse5 presses (got %d)", x2_presses);

            // Window-thread consumer (PageKeys rebind taking Mouse5): zero game leaks and zero ImGui presses.
            kui::g_menu_open = true;
            kui::input_capture_changed();
            kui::input_replay();
            imgui_events_taken();
            kui::g_consume_vk = VK_XBUTTON2;
            Run cap5_consume = run([] {
                send(WM_INPUT, RIM_INPUT, raw_mouse(RI_MOUSE_BUTTON_5_DOWN));
                send(WM_XBUTTONDOWN, MAKEWPARAM(MK_XBUTTON2, XBUTTON2), 0);
                send(WM_INPUT, RIM_INPUT, raw_mouse(RI_MOUSE_BUTTON_5_UP));
                send(WM_XBUTTONUP, MAKEWPARAM(0, XBUTTON2), 0);
            }, nullptr);
            kui::input_replay();
            const int consumed5_imgui = imgui_presses(4);
            imgui_events_taken();
            kui::g_consume_vk = 0;
            kui::g_menu_open = false;
            kui::input_capture_changed();
            kui::input_replay();
            imgui_events_taken();
            check(cap5_consume.game.empty() && consumed5_imgui == 0,
                  "captured Mouse5 taken on window thread (PageKeys rebind): zero game leaks and zero ImGui presses (got %d)",
                  consumed5_imgui);

            // While menu is closed, Mouse5 passes untouched to the game and never feeds ImGui.
            Run closed5 = run([] {
                send(WM_INPUT, RIM_INPUT, raw_mouse(RI_MOUSE_BUTTON_5_DOWN));
                send(WM_XBUTTONDOWN, MAKEWPARAM(MK_XBUTTON2, XBUTTON2), 0);
                send(WM_INPUT, RIM_INPUT, raw_mouse(RI_MOUSE_BUTTON_5_UP));
                send(WM_XBUTTONUP, MAKEWPARAM(0, XBUTTON2), 0);
            }, nullptr);
            kui::input_replay();
            const int closed5_imgui = imgui_presses(4);
            imgui_events_taken();
            check(closed5_imgui == 0 && closed5.game.size() == 4,
                  "closed-menu Mouse5 reaches game untouched and never reaches ImGui (imgui=%d, game=%zu):%s",
                  closed5_imgui, closed5.game.size(), game_text(closed5).c_str());

            // Focus loss while Mouse5 is held during capture clears g_x2_hide_up so later release is not trapped.
            kui::g_menu_open = true;
            kui::input_capture_changed();
            kui::input_replay();
            imgui_events_taken();
            Run focus5_drop = run([] {
                send(WM_INPUT, RIM_INPUT, raw_mouse(RI_MOUSE_BUTTON_5_DOWN));
                send(WM_XBUTTONDOWN, MAKEWPARAM(MK_XBUTTON2, XBUTTON2), 0);
                send(WM_KILLFOCUS, 0, 0);
                kui::g_menu_open = false;
                send(WM_INPUT, RIM_INPUT, raw_mouse(RI_MOUSE_BUTTON_5_UP));
                send(WM_XBUTTONUP, MAKEWPARAM(0, XBUTTON2), 0);
                send(WM_SETFOCUS, 0, 0);
            }, nullptr);
            kui::input_capture_changed();
            kui::input_replay();
            imgui_events_taken();
            check(!contains(focus5_drop.game, "020b ") && contains(focus5_drop.game, "020c 20000 0"),
                  "focus loss while Mouse5 held during capture clears g_x2_hide_up so later release is not trapped:%s",
                  game_text(focus5_drop).c_str());
        }

        ImGui_ImplWin32_Shutdown();
        ImGui::DestroyContext();
    }

    // Run last because attaching to a separate test HWND replaces g_chain for that window.
    // Windowed resize without WM_SIZE (WM_WINDOWPOSCHANGED swallowed returning 0 without DefWindowProc):
    // g_client_size must refresh from GetClientRect so mouse positions stay 1:1 with the new swapchain extent.
    {
        WNDCLASSW rc{};
        rc.lpfnWndProc = [](HWND h, UINT m, WPARAM w, LPARAM l) -> LRESULT {
            if (m == WM_WINDOWPOSCHANGED) return 0;  // omit DefWindowProc so Windows never synthesizes WM_SIZE
            return DefWindowProcW(h, m, w, l);
        };
        rc.hInstance = GetModuleHandleW(nullptr);
        rc.lpszClassName = L"KilnWindowPosResizeOnly";
        RegisterClassW(&rc);
        HWND rwin = CreateWindowExW(0, rc.lpszClassName, L"resize", WS_POPUP, 0, 0, 800, 600,
                                    nullptr, nullptr, rc.hInstance, nullptr);
        if (!rwin && under_wine())
            rwin = CreateWindowExW(0, rc.lpszClassName, L"resize", WS_POPUP, 0, 0, 800, 600,
                                   HWND_MESSAGE, nullptr, rc.hInstance, nullptr);
        check(rwin != nullptr, "create popup window whose WndProc swallows WM_WINDOWPOSCHANGED");
        if (rwin) {
            ImGui::CreateContext();
            ImGui::GetIO().DisplaySize = ImVec2(640, 480);
            check(ImGui_ImplWin32_Init(rwin), "ImGui Win32 backend on resize test window");
            kui::input_attach(rwin);
            SetWindowPos(rwin, nullptr, 0, 0, 640, 480, SWP_NOMOVE | SWP_NOZORDER | SWP_NOACTIVATE);
            kui::g_interactive = 1;
            kui::input_capture_changed();
            SendMessageW(rwin, WM_MOUSEMOVE, 0, MAKELPARAM(320, 240));
            kui::input_replay();
            kui::input_new_frame(640, 480);
            const std::string before_pos = imgui_positions();
            check(before_pos == " (320, 240)", "before mode switch: (320, 240) maps 1:1 on 640x480:%s", before_pos.c_str());
            imgui_events_taken();

            SetWindowPos(rwin, nullptr, 0, 0, 320, 200, SWP_NOMOVE | SWP_NOZORDER | SWP_NOACTIVATE);
            ImGui::GetIO().DisplaySize = ImVec2(320, 200);
            SendMessageW(rwin, WM_MOUSEMOVE, 0, MAKELPARAM(160, 100));
            kui::input_replay();
            kui::input_new_frame(320, 200);
            const std::string after_pos = imgui_positions();
            check(after_pos == " (160, 100)", "after resize without WM_SIZE: (160, 100) maps 1:1 on 320x200:%s",
                  after_pos.c_str());
            imgui_events_taken();

            // Negative drag coordinates remain valid across input_new_frame (g_vx_valid != g_vx >= 0), and multi-button
            // SetCapture/ReleaseCapture tracks buttons cleanly while capture is on and never captures when capture is off.
            const LPARAM neg_pt = MAKELPARAM(static_cast<WORD>(static_cast<int16_t>(-30)),
                                            static_cast<WORD>(static_cast<int16_t>(-20)));
            SendMessageW(rwin, WM_LBUTTONDOWN, MK_LBUTTON, MAKELPARAM(20, 20));
            const bool cap_granted = GetCapture() == rwin;
            if (cap_granted) {
                SendMessageW(rwin, WM_RBUTTONDOWN, MK_LBUTTON | MK_RBUTTON, MAKELPARAM(20, 20));
                SendMessageW(rwin, WM_LBUTTONUP, MK_RBUTTON, MAKELPARAM(20, 20));
                check(GetCapture() == rwin, "multi-button release keeps Win32 capture until last button is up");
                SendMessageW(rwin, WM_RBUTTONUP, 0, MAKELPARAM(20, 20));
                check(GetCapture() == nullptr, "releasing last button releases Win32 capture");
                SendMessageW(rwin, WM_LBUTTONDOWN, MK_LBUTTON, MAKELPARAM(20, 20));
                check(GetCapture() == rwin, "re-pressing inside capture acquires Win32 capture");
            }
            SendMessageW(rwin, WM_MOUSEMOVE, MK_LBUTTON, neg_pt);
            kui::input_replay();
            kui::input_new_frame(320, 200, [] { ImGui::GetIO().AddMousePosEvent(99, 99); });
            const std::string neg_pos = imgui_positions();
            check(neg_pos == " (-30, -20)", "negative drag coords (-30, -20) stay valid and block backend overwrite:%s",
                  neg_pos.c_str());
            imgui_events_taken();
            SendMessageW(rwin, WM_LBUTTONUP, 0, neg_pt);
            if (cap_granted) check(GetCapture() == nullptr, "button up after drag ends Win32 capture");

            kui::g_interactive = 0;
            kui::input_capture_changed();

            // Non-virtual MOUSE_MOVE_ABSOLUTE (without MOUSE_VIRTUAL_DESKTOP): origin must be (0, 0), not
            // GetSystemMetrics(0) (SM_CXSCREEN), so top-left (0, 0) lands at (0, 0) on a window at screen (0, 0).
            POINT origin_pt{0, 0};
            if (ScreenToClient(rwin, &origin_pt) && origin_pt.x == 0 && origin_pt.y == 0) {
                kui::g_interactive = 1;
                kui::input_capture_changed();
                SendMessageW(rwin, WM_INPUT, RIM_INPUT, raw_mouse(0, 0, 0, 0, MOUSE_MOVE_ABSOLUTE));
                kui::input_replay();
                imgui_events_taken();
                Sleep(270);
                SendMessageW(rwin, WM_INPUT, RIM_INPUT, raw_mouse(0, 0, 0, 0, MOUSE_MOVE_ABSOLUTE));
                kui::input_replay();
                const std::string abs_origin = imgui_positions();
                check(abs_origin == " (0, 0)",
                      "non-virtual MOUSE_MOVE_ABSOLUTE (0, 0) maps to origin (0, 0), not +SM_CXSCREEN:%s",
                      abs_origin.c_str());
                imgui_events_taken();
                kui::g_interactive = 0;
                kui::input_capture_changed();
            }

            SendMessageW(rwin, WM_LBUTTONDOWN, MK_LBUTTON, MAKELPARAM(20, 20));
            check(GetCapture() != rwin, "SetCapture never fires when capture is off");
            SendMessageW(rwin, WM_LBUTTONUP, 0, MAKELPARAM(20, 20));
            ImGui_ImplWin32_Shutdown();
            ImGui::DestroyContext();
            DestroyWindow(rwin);
        }
        UnregisterClassW(rc.lpszClassName, rc.hInstance);
    }

    std::printf("%s: %d checks, %d failed\n", g_fails ? "FAIL" : "PASS", g_checks, g_fails);
    return g_fails ? 1 : 0;
}
