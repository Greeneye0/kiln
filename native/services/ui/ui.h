// SPDX-License-Identifier: MIT
// kiln.ui internals shared by ui.cpp (service, frame, drawing table), vk.cpp (Vulkan interception + rendering) and
// input.cpp (game window input). See native/core/abi/services/kiln_ui.h and docs/re/client-render.md.
#pragma once
#include <windows.h>

#include <algorithm>
#include <atomic>
#include <cstdint>
#include <mutex>
#include <string>
#include <string_view>
#include <unordered_set>
#include <vector>

#include "dinput_pad.h"
#include "input_share.h"
#include "kiln_api.h"
#include "overlay_mode.h"
#include "pregame_diag.h"
#include "services/kiln_client.h"
#include "services/kiln_render.h"
#include "services/kiln_ui.h"
#include "services/kiln_ui_activity.h"
#include "services/kiln_ui_input.h"
#include "services/kiln_ui_widgets.h"
#include "trigger_mix.h"

namespace kui {

// Snapshots hold this state, not a bare callback. Unsubscribe cancels queued calls and waits for an in-flight call
// before the plugin may unload. A callback may unsubscribe itself (the gate is recursive).
struct CallbackLifetime {
    // Set once on a frame subscription only, for the optional panel reader. No work on frame dispatch.
    KilnOwner frame_owner = 0;
    // A recursive gate alone cannot distinguish self-unsubscribe from a nested callback canceling an outer one.
    // Keep the invocation stack so the latter cannot claim that the still-running outer call has drained.
    struct Invocation {
        CallbackLifetime* state;
        Invocation* outer;
        inline static thread_local Invocation* current = nullptr;
        explicit Invocation(CallbackLifetime* s) : state(s), outer(current) { current = this; }
        ~Invocation() { current = outer; }
        Invocation(const Invocation&) = delete;
        Invocation& operator=(const Invocation&) = delete;
    };
    std::recursive_mutex gate;
    std::atomic<bool> active{true};
    std::unique_lock<std::recursive_mutex> drain(bool nonblocking = false) {
        std::unique_lock lock(gate, std::defer_lock);
        if (nonblocking && Invocation::current) {
            for (auto* i = Invocation::current->outer; i; i = i->outer)
                if (i->state == this) return lock;
        }
        if (nonblocking && !lock.try_lock()) return lock;
        if (!nonblocking) lock.lock();
        return lock;
    }
};

// The kiln.ui callback running on this thread (null outside one): unsubscribe does not wait from inside a callback.
extern thread_local CallbackLifetime* t_callback;
inline thread_local const KilnUiFrame* t_in_frame = nullptr;
inline const KilnUiFrame* hud_frame_for(KilnOwner owner) {
    return t_callback && t_callback->frame_owner == owner ? t_in_frame : nullptr;
}

// ---- owner_retire.cpp (bugs-1206): what an owner registered with kiln.ui and kiln.render goes when it is revoked ----
// kiln-ui's owner-retiring observer (kiln.hooks subscribe_owner_retiring: the path every Kiln service takes for a revoked
// owner, whether a mod unloading, a plugin whose start failed or a stopped Greeneye generation). It runs on the revoking
// thread and never waits: a call already running ends on its own and none starts after (each dispatch checks `active`
// under the subscription's gate; game-UI snapshots check owner_gone before each call). From then on what the owner asks
// for is refused (KILN_ERR_REVOKED): each subscribe asks owner_gone under its list's mutex, and the observer marks it gone before
// it takes those mutexes, so a subscribe that races the revoke is either refused or removed by it. Owners are never reused.
bool owner_retire_attach(const KilnApi* api, KilnOwner owner);  // plugin main, before the services are registered
void KILN_CALL owner_retiring(KilnOwner retiring, void* user);   // the observer (the window-input harness calls it)
// Wraps the retired-owner set so inserts bump a lock-free generation; hot UI-frame checks avoid locking GoneOwners::mu.
struct TrackedOwnerSet {
    auto insert(KilnOwner o) {
        auto r = set_.insert(o);
        if (r.second) gen_.fetch_add(1, std::memory_order_release);
        return r;
    }
    size_t count(KilnOwner o) const { return set_.count(o); }
    bool empty() const { return set_.empty(); }
    size_t size() const { return set_.size(); }
    auto begin() const { return set_.begin(); }
    auto end() const { return set_.end(); }
    void clear() {
        set_.clear();
        gen_.fetch_add(1, std::memory_order_release);
    }
    uint64_t generation() const noexcept { return gen_.load(std::memory_order_acquire); }

private:
    std::unordered_set<KilnOwner> set_;
    std::atomic<uint64_t> gen_{0};
};
struct GoneOwners {
    std::mutex mu;
    TrackedOwnerSet owners;
};
inline GoneOwners& gone_owners() {
    static GoneOwners g;
    return g;
}
inline bool owner_gone(KilnOwner owner) {  // any thread; owner 0 never
    if (!owner) return false;
    GoneOwners& g = gone_owners();
    const uint64_t gen = g.owners.generation();
    if (gen == 0) return false;
    thread_local const GoneOwners* t_which = nullptr;
    thread_local uint64_t t_gen = 0;
    thread_local std::vector<KilnOwner> t_gone;
    if (t_which != &g || t_gen != gen) {
        std::lock_guard lk(g.mu);
        const uint64_t live_gen = g.owners.generation();
        t_gone.assign(g.owners.begin(), g.owners.end());
        std::sort(t_gone.begin(), t_gone.end());
        t_which = &g;
        t_gen = live_gen;
    }
    return std::binary_search(t_gone.begin(), t_gone.end(), owner);
}
// One subscription list's part: the owner's subscriptions switched off and dropped, not waited for (the caller holds the
// list's mutex). A later unsubscribe of one of them answers KILN_ERR_NOT_FOUND.
template <typename List>
size_t retire_owner_subs(List& subs, KilnOwner owner) {
    return std::erase_if(subs, [&](const auto& s) {
        if (!owner || s->owner != owner) return false;
        s->active.store(false, std::memory_order_release);
        return true;
    });
}
void frame_owner_retired(KilnOwner owner);   // ui.cpp: frame callbacks (subscribe_frame)
void keys_owner_retired(KilnOwner owner);    // keys.cpp: key subscribers
void input_owner_retired(KilnOwner owner);   // input.cpp: window-input and pointer-press subscribers
void own_owner_retired(KilnOwner owner);     // input_own.cpp: owning subscribers (their presses are nobody's)
void game_owner_retired(KilnOwner owner);    // game.cpp: screen, UI-tick and frame-tick subscribers, menu entries
void render_owner_retired(KilnOwner owner);  // render.cpp: render-frame demand (kiln.render acquire)
void wheel_owner_retired(KilnOwner owner);   // wheel.cpp: its open wheel closes (no callback)

extern const KilnApi* g_api;
extern KilnOwner g_owner;
void logf(int level, const char* fmt, ...);
// progress.json (kiln.progress v2 `mark`): the main menu, or a start's first world frame, drew. Once per process; any
// later call returns at an atomic test. `what` names it for the log line.
void start_drawn(const char* what);
uint64_t now_ms();

// ---- state (any thread) ----
extern std::atomic<uint32_t> g_demand;       // drawable layers registered by Kiln.Ui (HUD, windows, toasts)
extern std::atomic<uint32_t> g_interactive;  // interactive windows open
extern std::atomic<bool> g_menu_open;
extern std::atomic<uint32_t> g_menu_vk, g_menu_mods;
extern std::atomic<HWND> g_hwnd;             // the game window (from the swapchain's surface)
extern std::atomic<bool> g_text_input;       // ImGui wants text input (last frame)
extern std::atomic<bool> g_want_mouse;       // ImGui wants the mouse (last frame)
extern std::atomic<bool> g_wheel_active;     // a radial wheel is open (wheel.cpp)
extern std::atomic<bool> g_page_capture;     // the Kiln page in the game's main menu is opening or shown (menu_page.cpp)
inline bool wheel_active() { return g_wheel_active.load(std::memory_order_relaxed); }
// The overlay's drawing turned off during this session (vk.cpp: a failed Vulkan submit, a fault, a present queue Kiln
// cannot draw with; ui.cpp overlay_turned_off). Set once, never cleared: from then on nothing of Kiln's captures the
// game's input or asks to draw, and the Mods entry shows the reason as with the drawing off from the start.
extern std::atomic<bool> g_overlay_failed;
inline bool overlay_failed() { return g_overlay_failed.load(std::memory_order_acquire); }
// The overlay draws in this session: its drawing was on at the start and has not turned off since.
inline bool overlay_draws() { return overlay_drawing_on() && !overlay_failed(); }
// Kiln's menu fell back to the game's own Mods rows in this session (since 0.2.0-dev.30.2): it was asked for in the
// overlay and no frame of the overlay was drawn and presented in about a second (overlay_guard.cpp overlay_menu_ask;
// another layer on the game's presents, say). The Mods entry then works as with the drawing off: its caption in the game's
// own menu, g_menu_open its state. Cleared by the next ask once a frame of the overlay was presented since, and when the
// drawing turns off (that state says it all then).
extern std::atomic<bool> g_menu_fell_back;
// Kiln's menu opens in the overlay: the overlay draws and its menu did not fall back.
inline bool menu_in_overlay() { return overlay_draws() && !g_menu_fell_back.load(std::memory_order_relaxed); }
// Kiln's menu is open in the overlay (g_menu_open), not as the Mods entry's caption after the fallback.
inline bool menu_open_in_overlay() {
    return g_menu_open.load(std::memory_order_relaxed) && !g_menu_fell_back.load(std::memory_order_relaxed);
}
// vk.cpp, once, on the present call after the overlay's drawing turned off, outside the overlay's locks: the one log
// line (at `level`: an error for a failure, a warning for a present Kiln cannot draw in), kiln.ui's status, the Mods
// caption, the capability rows and the crash guard (ui.cpp). `reason` is short (the Mods caption and Ui.Status.Error
// carry it), `detail` goes into kiln.log only. `next`: what the next start does, when it is not "tries the overlay again"
// (frame generation's queue: the same while frame generation is on); null or "" = the usual.
void overlay_turned_off(int level, const char* reason, const char* detail, const char* next = nullptr);
const std::string& overlay_off_reason();  // the reason (after overlay_failed() said true), else ""
// overlay_turned_off, with g_overlay_failed set: what the last drawn frame left set lets go of the game's input. ImGui's
// text field flag is not built again (key bindings would take every press for typing: KilnUiKey.text_input), and
// Kiln's menu, no longer shown, is closed (Escape would close it instead of reaching the game; a Keys page that was
// waiting for a key would take the next press). The menu key opens the Mods entry's caption, as with drawing off.
inline void release_input_after_turn_off() {
    g_text_input.store(false);
    g_menu_open.store(false);
    g_menu_fell_back.store(false);
}
inline bool capturing() {
    return overlay_draws() && (menu_open_in_overlay() || g_page_capture.load(std::memory_order_relaxed) ||
           g_interactive.load(std::memory_order_relaxed) > 0 || wheel_active());
}
// What kiln.ui.input's shares take now (input_share.cpp sets it; 0 without a share).
extern std::atomic<uint32_t> g_share_mode;
constexpr uint32_t kShareMouse = 1;    // the mouse is a panel's, in play: as for a Kiln screen, the keys aside
constexpr uint32_t kShareHover = 2;    // a panel on a screen with the game's cursor: clicks over Kiln panels are Kiln's
constexpr uint32_t kSharePad = 4;      // the whole controller is a panel's
constexpr uint32_t kShareFilters = 8;  // a stick, a trigger or the mouse's look is filtered
// The mouse is Kiln's (a Kiln screen or a panel share): its motion, buttons and wheel stay from the game, Kiln's cursor.
inline bool mouse_captured() {
    return capturing() || ((g_share_mode.load(std::memory_order_relaxed) & kShareMouse) != 0 && overlay_draws());
}
// The game sees an idle controller (a Kiln screen or a whole-pad share).
inline bool pad_captured() { return capturing() || (g_share_mode.load(std::memory_order_relaxed) & kSharePad) != 0; }
// Something to draw this frame. The native fallback menu counts too.
extern std::atomic<uint32_t> g_render_demand;  // kiln.render acquire_frames handles (render.cpp)
extern std::atomic<uint32_t> g_footer_demand;  // Kiln's mark next to its line in the main menu's footer (menu_footer.cpp)
extern std::atomic<uint32_t> g_graphics_demand;  // the graphics readout (graphics.cpp)
extern std::atomic<uint32_t> g_chat_completion_demand; // focused native slash-command suggestions (issue #44)
extern std::atomic<uint32_t> g_chat_click_demand;      // clickable Kiln lines in a chat that frees the mouse (chat_click.cpp)
extern std::atomic<uint64_t> g_texture_due_ms;         // kiln.render's next capture (now_ms; UINT64_MAX: none) (render_texture.cpp)
extern std::atomic<uint32_t> g_faces_demand;           // kiln.render's drawable world face batches (faces.cpp)
inline bool texture_capture_due() {
    const uint64_t due = g_texture_due_ms.load(std::memory_order_relaxed);
    return due != UINT64_MAX && now_ms() >= due;
}
inline bool want_draw() {
    return overlay_draws() && (mouse_captured() || g_demand.load(std::memory_order_relaxed) > 0 || g_render_demand.load(std::memory_order_relaxed) > 0 ||
                                    g_footer_demand.load(std::memory_order_relaxed) > 0 || g_graphics_demand.load(std::memory_order_relaxed) > 0 ||
                                    g_chat_completion_demand.load(std::memory_order_relaxed) > 0 ||
                                    g_chat_click_demand.load(std::memory_order_relaxed) > 0 || texture_capture_due() ||
                                    g_faces_demand.load(std::memory_order_relaxed) > 0);
}
bool in_frame();  // the calling thread is inside the overlay frame's callbacks (drawing calls work)

void set_error(const char* fmt, ...);
KilnHandle next_handle();                    // one handle space for every kiln.ui subscription (any thread)
extern std::atomic<uint32_t> g_hover_panels; // Kiln panels that take the mouse only while it is over them

// ---- chat_input_probe.cpp (GitHub issue 44: Up/Down history in the game's chat field) ----
bool chat_input_probe_install();  // game_install: observe the chat fields, enable history/completion when requested
bool KILN_CALL mod_keys_blocked(); // any thread, Kiln menu/page, wheel or native chat edit focus
void chat_input_frame_end(uintptr_t sys10);  // game's UI thread, focus and native rectangle conversion
void chat_input_log_reset();      // a server/world change retires the panel, its keys and pending field edits
void chat_input_exit();           // on_unload: writes the history file still pending, stops its writer thread
KilnResult chat_completion_io(KilnUiChatCompletion* io);  // internal managed snapshot/selection/replacement, NOT game call
KilnResult chat_search_io(KilnUiChatSearch* io); // internal Ctrl+R search snapshot/mouse selection, NOT a game call
int chat_env_switch(const char* name);            // an environment switch: 1 or 0, else -1 (chat_input_probe.cpp)
bool chat_kiln_json_option(const char* key, bool fallback);  // kiln.json "ui": {key: bool}, read now (chat_setting.h)
long long chat_kiln_json_number(const char* key, long long fallback);  // kiln.json "ui": {key: integer}, read now
class LiveSetting;  // chat_setting.h: a switch that may be asked for every frame
bool chat_kiln_json_live(LiveSetting& setting);  // its value, read again when kiln.json changed; any thread
// The chat field with typing focus after this UI frame (1 HUD, 2 Social) and its rectangle in overlay pixels; false: none.
// Game's UI thread, after chat_input_frame_end (chat_click.cpp).
bool chat_field_focus(uint32_t* field, float px[4]);
bool chat_field_geometry();  // the chat field's rectangle is followed at all (Tab completion or the history's search on)
// ---- chat_offline.cpp (lane chat-offline: the game's own chat in an offline world) ----
bool chat_offline_install();                       // game_install: feature chat.ui.offline, its three mid hooks
KilnResult chat_offline_io(KilnUiChatSearch* io);  // Kiln.Ui's private ops 4 and 5 on the chat_search slot
bool chat_offline_op(uint32_t operation);          // one of those ops

// ---- chat_rich.cpp (GitHub issue 44 phase 2: Kiln's rich lines in the game's chat) ----
bool chat_rich_install();        // game_install: the two mid hooks in the chat line renderer, unless switched off
void chat_rich_after_frame();    // game's UI thread, after each UI frame: pins, crash guard, the style colours' read
void chat_rich_exit();           // on_unload: the crash guard's marker goes
KilnResult chat_lines_io(KilnUiChatLines* io);  // internal Kiln.Ui RichLine feed and Caps flags, NOT a game call
// chat_lines ops past kiln_ui.h's 1-8 (GitHub #44 leftovers, 0.2.0-dev.32.24; Kiln.Ui only, like the rest of the slot, and
// kept out of the public header as the completion slot's ops 6-9 are): 9 the server's sensitive commands, 10 the chat
// history's state, 11 clear the chat history (chat_input_probe.cpp chat_history_io; Kiln.Ui ChatHistoryNative.cs).
inline constexpr uint32_t kChatLinesSensitive = 9, kChatLinesHistory = 10, kChatLinesHistoryClear = 11;
KilnResult chat_history_io(KilnUiChatLines* io);  // chat_lines ops 9-11 (chat_input_probe.cpp)

// ---- chat_click.cpp (GitHub issue 44 phase 3: clickable Kiln lines in the game's chat; S3.1 geometry and hover) ----
bool chat_click_install();                     // game_install, after chat_rich_install and chat_log_install
void chat_click_after_frame(uintptr_t sys10);  // game's UI thread, after chat_input_frame_end: rectangles, checks, publish
KilnResult chat_click_io(KilnUiChatLines* io); // chat_lines op 5 (rects)
uint32_t chat_click_features();                // KILN_UI_CHAT_FEATURE_CLICK while clickable lines are on
uint32_t chat_click_changes();                 // moves whenever chat_click_features() changes

// ---- chat_log.cpp (GitHub issue 44 phase 4: the chat log's store, S4.1; memory only) ----
bool chat_log_install();                       // game_install: its ChatLogAdd link, unless switched off
bool chat_log_on();
size_t chat_log_pending();                     // lines that may still learn a name or drawn text (any thread, cheap)
// A line the game drew (UI thread, chat_click.cpp's LineRender hook): its fields, raw text and name, the drawn markup.
void chat_log_drawn(uint8_t type, uint32_t tag1, uint32_t tag2, uint64_t account, bool own, std::string_view text,
                    std::string_view name, std::string_view markup);
void chat_log_session(uint32_t link);          // chat_lines reset: the server link changed (a separator)
void chat_log_rich(uint32_t link, const uint8_t* body, size_t len);  // chat_lines put, a RichLine body that decoded
KilnResult chat_log_io(KilnUiChatLines* io);   // chat_lines ops 6 (read) and 7 (clear)
namespace chat_sensitive { class Names; }
void chat_log_sensitive(const chat_sensitive::Names& names);  // chat_lines op 9: the server's sensitive commands (any thread)
uint32_t chat_log_features();                  // KILN_UI_CHAT_FEATURE_LOG while the log is on
uint32_t chat_log_changes();
// While one lives on a thread, a line Kiln adds to the client's chat itself (ChatLogAdd from any caller) goes into the
// chat log as a local line (DESIGN 3.1 seam 1, for a future local-line adder; the chat log takes only the client's
// server-line handler's lines otherwise).
struct ChatLogLocalLine {
    ChatLogLocalLine();
    ~ChatLogLocalLine();
    ChatLogLocalLine(const ChatLogLocalLine&) = delete;
    ChatLogLocalLine& operator=(const ChatLogLocalLine&) = delete;
};

// The window procedure's one hook point for the game's chat field (input.cpp calls it on the window thread, before
// Kiln's own key handling). Set by chat_input_probe_install while chat history or its diagnostic runs; null otherwise,
// and in the input.cpp host harnesses, which do not link chat_input_probe.cpp.
struct ChatInputSink {
    // a key transition (scan: its scan code, 0 none); true keeps a press from the game
    bool (*key)(uint32_t vk, uint32_t mods, bool down, bool captured, uint32_t scan);
    bool (*text)(uint32_t ch);                                           // WM_CHAR / WM_UNICHAR; true drops a consumed Tab's character
    void (*ime)(bool composing);                                         // an IME composition started (true) or ended
    void (*blur)();                                                      // the window lost focus / the game was deactivated
};
void input_set_chat_sink(const ChatInputSink* sink);  // input.cpp; the sink must live for the process
// The chat field's controller buttons (lane chat-pad): a pad press or release (kiln.ui's pad codes, pad_keys.h; `mods`:
// the shoulders and triggers held) while Kiln does not have the input; true keeps a press from the game until its
// release. Called on the game's pad polling threads. input.cpp; null turns it off.
using ChatPadFn = bool (*)(uint32_t vk, uint32_t mods, bool down);
void input_set_chat_pad(ChatPadFn fn);

// ---- input.cpp ----
void input_install_iat();       // SetCursorPos / ClipCursor slots of the game exe (plugin main)
void input_hook_xinput();      // after XInput loads: idle pad for the game while Kiln has the input
void input_xinput_after_load(); // after every library load: input_hook_xinput once the game has started (xinput_order.h)
void input_xinput_game_ready(const char* why);  // the game has started: XInput is hooked from now on (any thread)
void input_poll_window();       // drawing off: discover this process's game window without Vulkan
void input_attach(HWND hwnd);   // subclasses the window (idempotent; re-subclasses when the game replaced its WndProc)
bool input_attached();
void input_replay();            // render thread, before ImGui::NewFrame: feeds queued window messages to ImGui
void input_capture_changed();   // render thread: capture started/stopped (cursor clip, ImGui mouse cursor)
void input_cursor_release();    // drawing failure / ImGui shutdown / Kiln unload: bounded window-thread cursor restore
// render thread, after input_replay, instead of ImGui_ImplWin32_NewFrame: runs the Win32 backend's frame (or
// `backend_new_frame`, a test's), sets the display to the swapchain's size and keeps Kiln's pointer the one Dear ImGui
// draws and hit-tests while Kiln has the mouse (pointer_space.h; since 0.2.0-dev.32.17)
void input_new_frame(float width, float height, void (*backend_new_frame)() = nullptr);
uint32_t input_take_pressed(uint32_t* mods);
void key_name(uint32_t vk, char* out, size_t cap);
// Runs the menu key, the wheel and the key subscribers; true = consumed. `mouse`: a mouse press (mouse_press.h), which
// only subscribers with KILN_UI_KEYS_MOUSE get (keys.cpp).
bool dispatch_key(const KilnUiKey& key, bool mouse = false);
bool input_key_held(uint32_t vk);         // the key is down now, as far as the window's messages have told (any thread)
// subscribe_window_input (kiln_ui.h v5): the window's input records for native subscribers. Any thread.
KilnResult input_feed_subscribe(KilnOwner owner, KilnUiWindowInputFn fn, void* user, KilnHandle* out);
KilnResult input_feed_unsubscribe(KilnHandle h);  // KILN_ERR_NOT_FOUND: not a window-input subscription
// subscribe_pointer_press (0.2.0-dev.30): left/right presses over the game's UI for native subscribers. Any thread.
KilnResult input_pointer_subscribe(KilnOwner owner, KilnUiPointerFn fn, void* user, KilnHandle* out);
KilnResult input_pointer_unsubscribe(KilnHandle h);  // KILN_ERR_NOT_FOUND: not a pointer subscription
void input_set_ui_state(uint8_t state);           // game.cpp: current keen::UiState (KILN_UI_STATE_*)

// ---- keys.cpp (the key subscribers: subscribe_key, v7 subscribe_key_ex) ----
KilnResult keys_subscribe(KilnOwner owner, KilnUiKeyFn fn, void* user, uint32_t flags, KilnHandle* out);  // KILN_UI_KEYS_*
KilnResult keys_unsubscribe(KilnHandle h);  // KILN_ERR_NOT_FOUND: not a key subscription
bool keys_dispatch(const KilnUiKey& key, bool mouse);  // to the subscribers that get it; true = one of them took it
bool keys_mouse_wanted();                  // a subscriber gets mouse presses (any thread)
// 0.2.0-dev.30.5: to the subscribers whose flags hold `need` (0 = every one: a keyboard key); true = one of them took it.
// Since 0.2.0-dev.31.13 a new press goes to the owning subscribers first (input_own.cpp): one that takes it owns it, and
// none of the subscribers gets it. `controller`: a pad's XInput user (KILN_UI_KEYS_PAD), 0 otherwise.
// Optional chat pad sink: after a new owner's offer, before ordinary key subscribers (never during capture).
bool keys_dispatch_to(const KilnUiKey& key, uint32_t need, uint32_t controller = 0, ChatPadFn chat = nullptr);
bool keys_pad_wanted();                    // a subscriber gets pad presses (KILN_UI_KEYS_PAD; any thread)
// A key Kiln makes itself is dispatched on this thread while on (input_synth_escape): keys_dispatch_to never offers it to
// the owning subscribers (kiln.ui.input). Returns the previous value (to restore).
bool keys_synthetic(bool on);
size_t keys_count();

// ---- input_own.cpp (kiln.ui.input, kiln_ui_input.h, 0.2.0-dev.31.13): a press an owning subscriber took is its own
// until the release (the rules: input_own.h) ----
struct OwnInput {
    uint32_t vk = 0, scan = 0, mods = 0, controller = 0, time = 0;
    float x = 0, y = 0, client_width = 0, client_height = 0;  // the pointer's
    bool text_input = false, captured = false;
};
KilnResult own_subscribe(KilnOwner owner, uint32_t sources, KilnUiOwnedFn fn, void* user, KilnHandle* out);
KilnResult own_unsubscribe(KilnHandle h);  // KILN_ERR_NOT_FOUND: not an owning subscription
uint32_t own_disown(KilnHandle h, uint32_t vk, uint32_t controller);
bool own_owns(KilnHandle h, uint32_t vk, uint32_t controller);
bool own_wanted(uint32_t sources);  // an owning subscriber of one of `sources` exists, or a press is claimed (any thread)
bool own_claimed();                 // a press is claimed (an owner's or nobody's) now (any thread)
// A later down or up of a claimed press: true = ownership decided it (nobody else may get it), *keep = keep it from the
// game. A new press of a claimed code ends that claim (lost) and answers false: offer it.
bool own_route(const OwnInput& e, bool down, bool repeat, bool* keep);
bool own_offer(const OwnInput& e);              // a new press, to the owners; true = one took it (keep it from the game)
void pad_keep_clear();
void pad_keep_record(pregame_diag::PadKeepKind kind, KilnOwner owner, uint32_t vk);
pregame_diag::PadKeeper pad_keep_get();
void own_leak(uint32_t vk, uint32_t controller);  // the game saw this press go down after all: its release reaches it
bool own_hidden(uint32_t vk, uint32_t controller);  // held, and the game has not seen it go down
uint32_t own_hidden_mk();                       // MK_* bits of such mouse buttons (cleared from the game's mouse messages)
uint32_t own_pad_owned(uint32_t controller);    // a controller's owned buttons (KilnUiPadState.owned bits)
void own_focus_lost();                          // window thread
void own_world_poll();                          // the game's UI thread, each frame (game.cpp)
bool client_state(KilnClientState* out);        // any thread; false: kiln.client is not registered, or it failed
const KilnUiInputApi* input_table();
const KilnUiActivityApi* activity_table();  // activity.cpp
// input.cpp: the pad view for kiln.ui.input pad_state (any thread)
KilnResult input_pad_state(uint32_t controller, KilnUiPadState* out);
// input.cpp (kiln#251 rumble): the controller the player last moved (KILN_UI_PAD_ACTIVE; a connected one when that one is
// gone; 0 before any poll), and the XInput library the game's polls go through (0 xinput1_4, 1 xinput1_3, 2 xinput9_1_0;
// -1: none polled yet). Any thread.
uint32_t input_rumble_active_pad();
int input_xinput_poll_dll();
// rumble.cpp (kiln_ui_input.h rumble_play .., kiln#251): the effects and the motors. Any thread.
KilnResult rumble_play(KilnOwner owner, const KilnUiRumble* r, KilnHandle* out);
KilnResult rumble_stop(KilnHandle h);
uint32_t rumble_stop_owner(KilnOwner owner);
KilnResult rumble_state(uint32_t controller, KilnUiRumbleState* out);
KilnResult rumble_set_game(uint32_t on, float strength);
uint32_t rumble_game(float* strength);
// kiln_ui_input.h trigger_play .. (kiln#401): a wired DualSense's adaptive triggers, sent with the motors. Any thread.
KilnResult trigger_play(KilnOwner owner, const KilnUiTrigger* t, KilnHandle* out);
KilnResult trigger_get(KilnHandle handle, KilnUiTrigger* out);
KilnResult trigger_stop(KilnHandle h);
uint32_t trigger_stop_owner(KilnOwner owner);
KilnResult trigger_state(uint32_t controller, KilnUiTriggerState* out);
void trigger_world_changed(uint32_t generation);  // retire held and waiting effects from the previous world
// game_triggers.cpp (kiln_ui_input.h game_trigger_listen .., kiln#401): the adaptive trigger effect the game requests
KilnResult game_trigger_listen(KilnOwner owner, KilnHandle* out);
KilnResult game_trigger_unlisten(KilnHandle h);
KilnResult game_trigger_read(uint64_t after, KilnUiGameTrigger* out, uint32_t item_size, uint32_t cap, uint32_t* written);
void game_triggers_owner_retired(KilnOwner owner);  // owner_retire.cpp
void game_triggers_after_frame();                   // own_world_poll, UI thread, each frame
void rumble_owner_retired(KilnOwner owner);  // owner_retire.cpp: its rumble and trigger effects end
void rumble_exit();                          // ui.cpp on_unload: motors stop, triggers released (waits for the writes)
// input.cpp's window procedure and pad poll (rumble.cpp): the game window is the foreground application or not (the motors
// stop while it is not and come back with it); the game window is destroyed (every motor stops, at once); controller
// 0..3 is connected again after a poll found it missing (what it should run at is sent again). Never wait for a write.
void rumble_focus(bool foreground);
void rumble_window_gone();
void rumble_pad_connected(uint32_t controller);
// Waits for the writes already handed to the thread pool (rumble_exit; the Wine harness).
void rumble_flush();
// dualsense.cpp (kiln_ui_input.h touch_status, touch_read; ui.pad_rumble.usb, ui.pad_touch; since 0.2.0-dev.33.3, kiln#271):
// the wired DualSense backend (dualsense.h). Any thread.
void dualsense_attached();         // input.cpp input_attach: the capability rows wait for the first rumble, trigger or touch call
bool dualsense_start();            // the first rumble, trigger or touch call starts it (a client with its window): true running
bool dualsense_running();
void dualsense_after_frame();      // own_world_poll, UI thread, each frame: starts it once the game reads a DualSense
// The controller slot for the input of the game's DualSense at device path `path` (lower case), or a ds::Manager::kNo..
// value (dualsense.h). `mine`: the slot it has (-1 none); `taken`: the slots of the game's other DirectInput pads.
int dualsense_place(const std::string& path, int mine, uint32_t taken);
void dualsense_devices_changed();  // input.cpp WM_DEVICECHANGE: look at the devices now
// rumble.cpp: sets both motors and both triggers. False: no wired DualSense has this slot, use XInput
bool dualsense_output(uint32_t controller, float low, float high, const trigger::Triggers& triggers, uint32_t* result);
uint32_t dualsense_slot(uint32_t controller);  // KILN_UI_PAD_SLOT_* (ABSENT while not running)
int dualsense_active_slot();  // the current slot of the last wired controller moved, or -1
bool dualsense_served();  // a wired DualSense has an open port at any controller
uint64_t dualsense_samples(uint32_t controller);
void dualsense_focus(bool foreground);
void dualsense_world_changed(uint32_t generation);  // client generation changed, before this frame reaches mods
void dualsense_crash_zero();       // rumble.cpp's crash stop: motors and triggers
void dualsense_exit();             // rumble_exit: motors to 0, triggers released, reads cancelled
const char* dualsense_slot_name(uint32_t slot);
KilnResult dualsense_touch_status(uint32_t controller, KilnUiTouchStatus* out);
KilnResult dualsense_touch_read(uint64_t after, KilnUiTouchSample* out, uint32_t item_size, uint32_t cap, uint32_t* written);
// input.cpp (since 0.2.0-dev.33.3): XInput's connected controllers as the game's last polls found them (bit c), and a
// wired DualSense at slot c in use (it becomes the active controller, KILN_UI_PAD_ACTIVE). Any thread.
uint32_t input_probe_xinput(bool wired);  // scan thread only: new slots no poll announced (no probe unless wired)
uint32_t input_xinput_connected_mask();
void input_pad_moved(uint32_t controller);
// dinput_pad.cpp (issue 401): a wired DualSense's own input, from the game's DirectInput reads (dinput_pad.h)
void dinput_pad_install();  // input_xinput_game_ready: never under the loader lock
// One read of the game's: its reader, the reader's DirectInput device, GetDeviceState's result and state (DIJOYSTATE2,
// changed to what the game may see). The game's input thread.
void dinput_pad_read(uintptr_t reader, void* device, long result, void* state);
// input.cpp: the slots for it (kiln::ui::dinput::Seat's Host). `reader` 0..3.
uint32_t input_reader_take(int reader, uint32_t slot);  // its turn, 0 when another controller has the slot
bool input_reader_has(int reader, uint32_t slot, uint32_t turn);
void input_reader_lost(int reader, uint32_t slot, uint32_t turn);
kiln::ui::dinput::Fed input_reader_poll(int reader, uint32_t slot, uint32_t turn, const kiln::ui::PadState& pad, uint32_t packet);
uint32_t input_reader_slots(int but);  // bit c: a reader other than `but` has slot c
bool input_captured();                 // the game sees an idle controller (pad_captured)
bool input_focused();                  // the game window has the keyboard focus
void input_reader_hooked();            // pad_state answers from now on
// input.cpp (input_device.h, 0.2.0-dev.32.2): kiln.ui.widgets' input (this overlay frame's snapshot: the device used last,
// the glyph family, triggers, right stick, held buttons; INVALID_ARGUMENT: NULL or size too small) and set_glyphs (the
// player's KILN_UI_PAD_GLYPHS_*; INVALID_ARGUMENT: not one). Any thread; the table's caller rules are widgets_core.cpp's.
KilnResult input_widgets_input(KilnUiWidgetsInput* out);
KilnResult input_set_glyphs(uint32_t family);
// input.cpp: one controller button's transition from the XInput hook (pad_keys.h Tracker's callback): owned presses,
// then the key subscribers. true = keep this press from the game until its release. Polling thread.
bool pad_key(uint32_t controller, uint32_t vk, bool down, uint32_t mods, bool captured, bool disconnected = false);
// input.cpp: a pad's B as Escape while Kiln has the input (the XInput hook, polling thread): its press and release to Kiln's
// own Escape and the key subscribers, never to the owning subscribers (kiln.ui.input: they were offered the B itself).
void input_synth_escape();

// ---- ui.cpp ----
// Builds one ImGui frame (NewFrame, frame callbacks, the fallback menu, Render). Render thread. False = nothing drawn.
bool build_frame(float width, float height, float dpi_scale);
bool imgui_ready();
bool imgui_create(HWND hwnd, float dpi_scale);  // context + Win32 backend + fonts (render thread)
void imgui_destroy();

// ---- input_share.cpp (kiln.ui.input's shares; the rules: input_share.h) ----
uint32_t own_world_generation();                  // input_own.cpp: kiln.client's world generation, 0 without it
void share_frame(const KilnUiScreen& screen);     // game.cpp, each UI frame: the screen and the world
void share_focus_lost();                          // the window lost the focus
bool share_escape();                              // Escape went down: true = a mouse panel took it
void share_menu_held();                           // Menu / Start was held on a pad (input.cpp)
share::Effective share_effective();               // what the reads apply now
void share_owner_retired(KilnOwner owner);        // owner_retire.cpp
KilnResult share_take(KilnOwner owner, const KilnUiShare* share, KilnUiShareEndFn end, void* user, KilnHandle* out);
KilnResult share_set(KilnHandle share, const KilnUiShare* values);
KilnResult share_release(KilnHandle share);
KilnResult share_movement(float* out_xy);
KilnResult share_list(KilnUiShareInfo* out, uint32_t item_size, uint32_t cap, uint32_t* count);
int64_t game_ingame_hud();                        // game.cpp: keen::HudScreenType InGame of this build, -1 unknown

// ---- wheel.cpp (the radial wheel: native/services/ui/wheel_math.h has its rules) ----
KilnResult wheel_open(KilnOwner owner, const KilnUiWheel* def, KilnUiWheelFn fn, void* user, KilnHandle* out);
KilnResult wheel_open_tree(KilnOwner owner, const KilnUiWheelTree* def, KilnUiWheelFn fn, void* user, KilnHandle* out);
bool wheel_rings_shown();  // kiln.json "ui": {"wheelRings": true}: a wheel's sub-entries are outer rings (off: one ring)
KilnResult wheel_close(KilnHandle handle);
void wheel_frame(float width, float height, float dpi);  // render thread, inside the ImGui frame, when wheel_active()
bool wheel_on_key(const KilnUiKey& key);                 // window thread: Esc and the hold key; true = consumed
void wheel_cancel_undrawable();                          // render thread: the overlay is off; cancel an open wheel (fn(-1))

// ---- game.cpp (the game's own UI: screens, menu entries, crafting; docs/re/game-ui.md) ----
bool game_install();   // plugin main: resolve ui.json, hook the game's UI frame and menu-entry renderers
void game_ready();     // on_ready: kiln.craftmenu
bool game_screens_on();
bool game_menu_on(uint32_t menu);
bool game_in_menu();   // no world steps (boot, main menu, loading)
KilnResult game_screen(KilnUiScreen* out);
uint32_t game_screen_target();  // a chest's or factory's entity (play.target) of the last UI frame, else 0
KilnResult game_subscribe_screen(KilnOwner owner, KilnUiScreenFn fn, void* user, KilnHandle* out);
KilnResult game_subscribe_tick(KilnOwner owner, KilnUiTickFn fn, void* user, KilnHandle* out);
KilnResult game_subscribe_frame_tick(KilnOwner owner, KilnUiFrameTickFn fn, void* user, KilnHandle* out);
KilnResult game_menu_add(KilnOwner owner, uint32_t menu, int32_t order, KilnStr text, KilnUiMenuFn fn, void* user, KilnHandle* out);
KilnResult game_menu_set(KilnHandle entry, KilnStr text, uint32_t flags);
void game_menu_shown(uint32_t mode);                                     // KILN_UI_MENU_SHOW_* (menu_rows.h)
uint32_t game_menu_entries(KilnUiMenuEntry* out, uint32_t capacity);   // mods' entries (not Kiln's Mods entry)
KilnResult game_menu_activate(KilnHandle entry);                         // as if chosen in its menu
uint32_t game_menu_mode();                                                 // KILN_UI_MENU_SHOW_* now
size_t game_pause_mods_rows();                                             // visible mods' entries of the pause menu

// ---- menu_scroll.cpp (the pause menu in the game's own scroll view, an experiment: menu_scroll.h) ----
bool scroll_install(bool system_menu_hooked);  // game_install, after the SystemMenuEntry hook
uint32_t scroll_status();                      // KILN_UI_SCROLL_*
bool scroll_on();                              // the pause menu can scroll in this process now
void scroll_entry_next();                      // UI thread, before each call of the game's entry renderer: the top probe
void scroll_entry_drawn(bool chosen);          // UI thread, after each call of the game's entry renderer (`chosen`: it
                                               // returned true): the end probe, Quit chosen
void scroll_rows_drawn(uint32_t n);            // UI thread: Kiln drew n rows of its own in the pause menu (Settings' call)
void scroll_after_frame(uint64_t frame);       // UI thread, after each UI frame: the frame count, the crash guard
void scroll_exit();                            // on_unload (the process exits with code 0): the crash guard's marker goes
// ---- backpack_scroll.cpp (kiln#206: native Backpack grid scrolling and >128 slot vector growth) ----
bool backpack_scroll_install();                // game_install: resolve feature ui.backpack_scroll, install 4 mid hooks
void backpack_scroll_ready();                  // game_ready: resolve keen::HudScreenType Backpack/InGameMenu from kiln.types
void backpack_scroll_after_frame();            // UI thread, after each UI frame: crash guard idle/world-stop clearing
void backpack_scroll_exit();                   // on_unload: crash guard marker goes on orderly exit
bool game_unsubscribe(KilnHandle h);
void game_status_line(char* out, size_t cap);
uint64_t game_frames();                        // UI frames finished so far (any thread)

// ---- menu_footer.cpp (Kiln's line in the main menu's footer: feature ui.menu_footer, menu_footer.h) ----
bool footer_install();                        // game_install: resolve, copy the footer function, hook it
void footer_set(int32_t mods, uint32_t flags);  // any thread: the mods' count (< 0 unknown) and KILN_UI_FOOTER_* (Kiln.Ui)
void footer_after_frame(uintptr_t sys10);     // UI thread, after each UI frame: the canvas metrics for the mark
void footer_overlay();                        // render thread, inside the ImGui frame: the mark
void footer_texts_changed();                  // any thread: Kiln's texts changed (ui_text.h): the line in the new language

// ---- Kiln's own texts (ui_text.h; set_texts) ----
void game_texts_changed();                    // any thread: the Mods entry and the drawing-off caption in the new language
void game_overlay_turned_off();               // any thread, once: the Mods entry shows why the overlay's drawing went off
// overlay_guard.cpp (a pool thread), when Kiln's menu fell back (g_menu_fell_back): the Mods entry's caption says so, and
// the main menu's page, when it was the one asked for, is left for the game's main menu, where the caption shows.
void game_menu_fell_back();

// ---- menu_page.cpp (the Kiln menu as a page of the game's main menu: feature ui.menu_page) ----
bool page_install(bool main_menu_hooked);  // game_install, after the MainMenuEntry hook: resolve, hook Credits
bool page_usable();                        // the feature, its hook and a host (menu_page_host(1)), not given up
bool page_active();                        // opening or shown (any thread)
bool page_open_from_entry(void* entry_state);  // UI thread, MainMenuEntry hook: Kiln's MODS entry activated; true = opened
void page_main_menu_drawn(void* entry_state);  // UI thread, MainMenuEntry hook at the Settings call site, every frame
void page_after_frame(uintptr_t sys10, uint64_t frame);  // UI thread, after each UI frame
bool page_menu_key();                      // window thread: the menu key; true = handled (leave, or the page will open)
bool page_escape();                        // window thread: Escape / gamepad B; true = consumed (leave)
void page_leave();                         // any thread
void page_drawn();                         // render thread: a host drew the page this overlay frame
void page_host(uint32_t on);
KilnResult page_state(KilnUiMenuPage* out);
void page_status_line(char* out, size_t cap);

// ---- the game's popup panels over its UI (popups.cpp, feature ui.popups, GitHub issue 117) ----
bool popups_install();                                    // game_install, after the frame hook: resolve, hook the builder
void popups_frame_begin();                                // UI thread, GameUiFrame hook, before the game's frame
void popups_after_frame(uintptr_t sys10, uint64_t frame);  // UI thread, after each UI frame: publish what it drew
KilnResult popups_state(KilnUiPopups* out);                // any thread (kiln.ui's popups)
bool popup_rect_plausible(const KilnUiPopupRect& r);

namespace textstyle { struct Style; }
const textstyle::Style& style_text(uint32_t id); // render thread only: cached game text style (unavailable means NONE)
bool style_push_font(uint32_t font);       // style.cpp: KILN_UI_FONT_*; false = not loaded (nothing pushed)

// ---- style.cpp (the looks: Kiln's, the game's, the player's, mods' themes; the game's font and colours, mod fonts, images) ----
void style_apply_base(float scale);          // the looks at this scale; windows that push nothing get the player's
void style_push(uint32_t style);             // inside a frame: KILN_UI_STYLE_*
bool theme_push(KilnHandle theme);           // inside a frame; false: no such theme (nothing pushed); style_pop pops it
void style_pop();
size_t style_depth();                        // looks pushed now (render thread)
void style_frame_begin();                    // render thread, before NewFrame: fonts, colours, looks and textures
void style_frame_end();                      // render thread, after the frame: unbalanced pushes
float style_scale();
uint64_t KILN_CALL style_generation();  // changes to the overlay's looks and font sources, any thread
float user_scale();                          // the player's scale (set_look), any thread
bool style_push_font_handle(KilnHandle font);  // inside a frame: a mod font; false = not in the atlas (nothing pushed)
KilnResult theme_create(KilnOwner owner, const KilnUiThemeDef* def, KilnHandle* out);  // any thread
KilnResult theme_free(KilnHandle theme);                                              // any thread
KilnResult look_set(const KilnUiLook* look);                                           // any thread (the caller is checked in ui.cpp)
KilnResult look_info(KilnUiLookInfo* out);                                             // any thread
KilnHandle font_load(KilnOwner owner, const void* data, size_t len);                   // any thread; 0 refused
void font_free(KilnHandle font);                                                       // any thread
KilnHandle image_load(KilnOwner owner, const void* png, size_t len);
// A PNG's pixels without an image (RGBA8, rows tight), within image_load's limits. Any thread.
bool image_decode_png(const void* png, size_t len, std::vector<uint8_t>* rgba, uint32_t* w, uint32_t* h);
KilnHandle image_load_rgba(KilnOwner owner, const uint8_t* rgba, uint32_t w, uint32_t h);  // w*h*4 bytes, copied
int32_t image_state(KilnHandle h);  // image_budget.h: unknown, waiting, ready, failed
bool image_size(KilnHandle h, uint32_t* w, uint32_t* hgt);
void image_draw(KilnHandle h, float w, float hgt);
bool image_button(const char* id, KilnHandle h, float w, float hgt);
// image_ex: KILN_UI_IMAGE_DRAW_* flags, uv all 0 = whole; id null = an image (false), else a button. Inside a frame.
bool image_draw_ex(const char* id, KilnHandle h, uint32_t flags, float w, float hgt, float u0, float v0, float u1, float v1);
bool image_opaque_rect(KilnHandle h, uint32_t* x, uint32_t* y, uint32_t* w, uint32_t* hgt);  // any thread
void image_free(KilnHandle h);
}  // namespace kui
struct ImTextureRef;
namespace kui {
bool image_texture(KilnHandle h, ImTextureRef* out);  // render thread

// ---- render.cpp (kiln.render: drawing for mods, the game's camera) ----
bool render_install();                 // plugin main: the camera hook (feature render.camera)
// The camera of the frame being rendered, for code that runs inside the frame's render (render.instanceStage), where
// kiln.render's own snapshot is still the last frame's: metres, a unit direction, the third-person distance.
bool render_frame_camera(double eye[3], double forward[3], double* distance);
const void* render_table();            // the KilnRenderApi

// ---- outline.cpp (kiln.render v2's outlines: the game's highlight on an entity's model; outline_core.h) ----
bool outline_init();                   // plugin main: what sigdb found (feature ui.world_outline); nothing is hooked here
// self_invisible.cpp (0.2.0-dev.32.37): hide items attached to invisible players, including mod copies.
bool self_invisible_init();            // plugin main: feature ui.self_invisible; the client Pre wraps the stages
KilnResult KILN_CALL outline_add(KilnOwner owner, KilnEntity entity, const KilnRenderOutline* opts, KilnHandle* out);
KilnResult KILN_CALL outline_info(KilnHandle handle, KilnRenderOutlineInfo* out);
KilnResult KILN_CALL outline_remove(KilnHandle handle);
KilnResult KILN_CALL outline_clear(KilnOwner owner);
KilnResult KILN_CALL outline_status(KilnRenderOutlineStatus* out);
// v5 (0.2.0-dev.32.13): a through-walls request's model shape, and whether shapes work here
KilnResult KILN_CALL outline_shape(KilnHandle handle, KilnRenderOutlineShape* out, void* head, uint32_t cap);
KilnResult KILN_CALL outline_shape_status(KilnRenderShapeStatus* out);
// 1.0: the colour of a running outline, how many colours show at once, the living copy of a COPY outline
KilnResult KILN_CALL outline_set_color(KilnHandle handle, uint32_t rgba, uint32_t pulse);
KilnResult KILN_CALL outline_color(KilnHandle handle, KilnRenderOutlineColor* out);
KilnResult KILN_CALL outline_colors(KilnRenderOutlineColors* out);
KilnResult KILN_CALL outline_copy(KilnHandle handle, KilnRenderOutlineCopy* out);

// ---- gate_kind.cpp (the Gate's client-owned kind localRender, lane G15) ----
void gate_attach(const KilnApi* api, KilnOwner owner);  // plugin main, before the game's UI goes in
void gate_game_ui(const char* what);                    // Kiln's own line in the game's menus went in: recorded under kiln.ui
// kiln.render's outline members as the table serves them: outline.cpp's, recorded with the Gate under their caller
KilnResult KILN_CALL gate_outline_add(KilnOwner owner, KilnEntity entity, const KilnRenderOutline* opts, KilnHandle* out);
KilnResult KILN_CALL gate_outline_remove(KilnHandle handle);
KilnResult KILN_CALL gate_outline_clear(KilnOwner owner);

// ---- graphics.cpp (Kiln's own graphics tools: the frame cap, DLSS settings, the readout; docs/kiln/graphics.md) ----
void graphics_start(bool optiscaler, bool streamline);  // plugin main, after overlay_guard_start: kiln.json, what steps aside
bool graphics_wants_load_hook();  // DLSS is to be hooked when NVIDIA's DLSS core loads (the LoadLibraryExW hook must be in)
void graphics_after_load();       // after every library load (load_hook.h; may hold the loader lock): NVIDIA's DLSS core
void graphics_present();          // render thread, right after the game's frame went to vkQueuePresentKHR (no lock held):
                                  // the frame counts, and the frame cap's wait for the game's next slot
extern std::atomic<bool> g_graphics_present;  // graphics_present has work: the cap or the readout is on, or was just
                                              // turned off (its counts are cleared once)
// vk.cpp's present hook, after the game's present: one relaxed load while the frame cap and the readout are off.
inline void graphics_after_present() {
    if (g_graphics_present.load(std::memory_order_relaxed)) graphics_present();
}
void graphics_overlay();          // render thread, inside the ImGui frame: the readout
KilnResult graphics_set(const KilnUiGraphics* settings);  // any thread (Kiln.Ui; ui.cpp refuses native plugins)
KilnResult graphics_status(KilnUiGraphicsStatus* out);     // any thread

// ---- subsurface_shader.cpp (Vulkan calls in subsurface_shader.h) ----
namespace subsurface {
void start();  // switches and overlay mode
void ready();  // all service tables are now published
bool hooks();  // install alongside fog and glow until demand is known
}

// ---- fog_shader.cpp (kiln#203: the fog shader patch; its Vulkan hooks are declared in fog_shader.h, which needs the Vulkan headers) ----
void fog_shader_start();  // plugin main, right after overlay_guard_start: kiln.json ui.fogPatch, KILN_FOG_PATCH, the state files
bool fog_shader_on();     // ui.fogPatch and the overlay's hooks are on
bool compute_patches_on(); // voxel shading needs these two hooks independently of ui.fogPatch

// ---- mesh_glow_shader.cpp (kiln#325: held-weapon G-buffer shader patch; Vulkan hooks in mesh_glow_shader.h) ----
void mesh_glow_shader_start();
bool mesh_glow_shader_on();
// The same swap with the character overlay linked into the shader (mesh_glow_shader.cpp; overlay_patch.h).
bool mesh_glow_swap_on();                  // vk.cpp hands the game the swap's hooks: the glow, or overlays
void overlay_shader_demand();              // a mod uses overlays (any thread); counts before the first G-buffer shader
// false: overlays are not drawn, and why; `choice`: nothing is wrong (no mod, switched off, or a restart is needed)
bool overlay_shader_on(std::string* why, bool* choice = nullptr);
bool overlay_shader_offsets(uint32_t* member3_off, uint32_t* member4_off);  // once a linked shader runs
// Once any linked shader exists, drawing or not: every record the upload tap writes keeps its tint bytes honest.
bool overlay_shader_linked(uint32_t* member3_off, uint32_t* member4_off);
uint32_t mesh_glow_shaders_patched();
bool mesh_glow_shader_offsets(uint32_t* member3_off, uint32_t* member4_off);
bool mesh_glow_shader_watch_missed();
std::string mesh_glow_shader_off_reason();

// ---- upscale.cpp (phase B): declared in upscale.h, which needs the Vulkan headers ----

// ---- vk.cpp ----
bool vk_install();  // called once vulkan-1.dll is loaded (from the LoadLibraryExW hook)
void vk_memory_check_start();  // plugin main, beside fog_shader_start: kiln.json ui.overlayMemoryCheck, KILN_UI_MEMORY_CHECK (the overlay's graphics-memory check)
bool vk_video_memory(uint64_t* used, uint64_t* budget);  // the card's memory (ui_memory_internal.h). Any thread
bool vk_device_name(char* out, size_t cap);  // the name of the card the game draws with; false until it is known. Any thread
void vk_extent(uint32_t* width, uint32_t* height);  // the game window's swapchain (any thread; 0 before one exists)
void vk_status(KilnUiStatus* out);
// A window message the display's scale follows (display_scale.h: WM_DPICHANGED, WM_DISPLAYCHANGE, WM_WINDOWPOSCHANGED):
// noted for the next overlay frame, which works the scale out again. The window procedure's thread (input.cpp).
void vk_display_message(HWND hwnd, uint32_t msg, uint64_t wparam);
// A Vulkan function of the game's device, from the driver and not through Kiln's own hooks. Any thread; null: none yet.
void* vk_device_function(void* device, const char* name);
uint64_t vk_presents();  // frames the game presented through Kiln's present hook (the overlay crash guard)
bool vk_drawing();       // a present call is making the overlay's frame right now (vk.cpp draw(), past its checks)
KilnResult vk_subscribe_pre_overlay(KilnOwner owner, KilnUiPreOverlayFn fn, KilnUiSwapchainGoneFn gone, void* user, KilnHandle* out);
bool vk_unsubscribe(KilnHandle handle);
void vk_set_pre_overlay_demand(uint32_t count);
void vk_add_swapchain_usage(uint32_t usage);

}  // namespace kui
