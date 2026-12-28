// SPDX-License-Identifier: MIT
// gate: binder hosted (kiln-emf: EMF packages as Gate sub-owners emf:<mod>; their writes through the services' owned members and binders, in-place component writes by diff, write_memory as raw entries; reads through Kiln's services)
// The EmfApi table, v24 mod windows (window_open, window_update, window_close) and v26 pictures (image_load), drawn
// with kiln.ui (Kiln's ImGui overlay) in the game client.
//  - One window at a time, as in EMF. While it is open kiln-emf takes the mouse and keyboard (kiln.ui capture); Esc,
//    its close_key or its X close it (CLOSED, BY_PLAYER). Clicks are queued on the render thread and reach the mod's
//    callback after the next step of the world the window named, on that world's thread, as EMF delivers them.
//  - A dedicated server has no overlay: window_open is refused and image_load answers 0 there (EMF's behaviour).
//  - Right clicks on a widget with a key (button, row, slot, picture) are EMF_UI_RIGHT_CLICK events, like the left clicks
//    (kiln.ui v2's is_item_clicked); a kiln.ui without it reports none.
//  - Differences: EMF's console look and its debug-bridge commands are not reproduced (the widgets are plain ImGui
//    widgets).
//  - Windows keep Kiln's movable, appearing-only placement. With UI size constraints they follow content height
//    up to 85% of the frame; older UI tables keep appearing-only sizing.
//  - window_open is refused while a wheel is open (api_wheel.cpp), as EMF documents.
//  - Pictures: PNG files (or a folder of PNG frames) decoded by kiln-emf (png_decode.h) and handed to kiln.ui's
//    image_load_rgba; EMF's limits (512 x 512, 64 frames, 128 pictures, 64 MB) and path rules (the mod's folder,
//    absolute, "portrait:<key>"). A picture that does not fit in the 64 MB, or finds no room in kiln.ui (960 pictures for
//    every mod), lets go of the pictures used longest ago instead of being refused (kiln#498): never one on the screen
//    (drawn in the last 2 s or 30 frames) or lent to a map marker or canvas. One let go keeps its handle, draws nothing
//    for a moment and loads again on kiln-emf's disk thread when it is drawn. Refused as before only when nothing may go.
//  - kiln.log (support reports): under the mod, each window open, each real change of what it shows (title, widget
//    count, clickable widgets' keys and texts, other texts; v26::window_log_summary), each click delivered to the mod and
//    the close. Bounded: an update with the same content logs nothing, 20 change lines per open window, 300 window
//    lines per mod and world session.
//  - kiln.emf.window (window_service.h, kiln#417): a window opened through the Lua host's private table
//    (lua_host/window_api.h) may ask for the game's look, with a detail pane, list-row texts and a text box. Kiln.Ui
//    draws it while its claim holds and hands the player's clicks, texts and close back; everything else stays here.
//    Without a claim the same window is drawn here the plain way: the rows, then the detail rows, a row's subtitle,
//    trailing text and badge after its text; a text box is left out (one line in kiln.log says so).
#include <intrin.h>

#include <algorithm>
#include <cmath>
#include <deque>
#include <fstream>
#include <map>
#include <optional>
#include <set>

#include "emf_internal.h"
#include "mod_keys.h"
#include "png_decode.h"
#include "v26_model.h"
#include "window_service.h"
#include "../lua/src/lua_host/window_api.h"

namespace kemf {

namespace {

struct WindowLifetime { std::atomic<bool> ended{false}; };

struct Pending {
    EmfUiCallback cb;
    void* user;
    Mod* mod;
    std::string window, key;
    uint32_t kind, reason;
    uint8_t world_kind;
    std::shared_ptr<WindowLifetime> lifetime;
    std::string label;  // a click's widget text, for the log line
    std::string text{};  // kInput: the text box's text
    void (*input_cb)(EmfWorld*, const char*, const char*, const char*, void*) = nullptr;
};
constexpr uint32_t kInput = KILN_EMF_WINDOW_EVENT_INPUT;  // a Pending kind beside EMF_UI_CLICK, _RIGHT_CLICK and _CLOSED

// the private table's layouts are the model's (v26_model.h reads them without the Lua host's header)
static_assert(sizeof(emf::lua::WindowLookRow) == sizeof(v26::WindowLookRowIn) &&
              offsetof(emf::lua::WindowLookRow, max) == offsetof(v26::WindowLookRowIn, max) &&
              sizeof(emf::lua::WindowLookDef) == sizeof(v26::WindowLookIn) &&
              offsetof(emf::lua::WindowLookDef, input) == offsetof(v26::WindowLookIn, input) &&
              offsetof(emf::lua::WindowLookDef, actions) == offsetof(v26::WindowLookIn, actions));

std::mutex g_win_mutex;
std::optional<v26::WindowRequest> g_win;  // the open window
Mod* g_win_mod = nullptr;
std::mutex g_ui_mutex;
std::atomic<bool> g_shutdown{false};
bool g_stopping[KILN_WORLD_KINDS]{};
std::deque<Pending> g_events;
std::shared_ptr<WindowLifetime> g_win_lifetime;
std::vector<Pending> g_targets; // includes windows whose events are in an in-flight delivery batch
KilnHandle g_frame = 0, g_key = 0;
std::atomic<bool> g_open{false};
// kiln.emf.window (g_win_mutex unless atomic)
std::atomic<uint32_t> g_generation{0};
std::atomic<uint64_t> g_consumer_until{0};  // when the consumer's last claim runs out (now_ms()); 0: none
uint32_t g_serial = 0;                      // the open window's opening number
bool g_capture = false;                     // kiln.ui's capture is ours now
bool g_consumer_draws = false;              // what the last snapshot or frame saw (its change moves the generation)
bool g_input_logged = false;                // the open window's "text box not shown" line is written

struct Image {
    std::vector<KilnHandle> frames;
    uint32_t w = 0, h = 0;
    bool resolving = false;  // claimed for upload; still pending for marker retries
    bool shared = false;     // a second caller already received the handle during its first upload
    std::string pending;  // a portrait key still being drawn: no frames yet, loaded when the drawing finishes
    // kiln#498: a picture that does not fit lets go of those used longest ago; one let go loads again when it is drawn
    std::string name;            // as the mod asked for it (log lines)
    std::filesystem::path file;  // its PNG file or folder, read again to load it again
    uint64_t bytes = 0;          // the RGBA bytes its frames hold now
    uint64_t want_bytes = 0;     // the RGBA bytes it needs when loaded (0: not known yet)
    uint64_t used = 0;           // g_image_use when it was last drawn, lent or loaded
    bool drawn = false;          // drawn by a window at least once
    uint64_t drawn_ms = 0, drawn_frame = 0;  // when it was last drawn
    bool lent = false;           // a canvas snapshot may keep its first frame until shutdown
    std::weak_ptr<MarkerLoan> markers;  // a marker being set or stored keeps the picture, even while loading
    bool released = false;       // no frames, but wants them: let go to make room, or kiln.ui had no room for it yet
    bool loading = false;        // queued on kiln-emf's disk thread to load again, or loading there
    bool gave_up = false;        // kiln.ui had no room for kImageGiveUpMs: no more tries until image_load asks again
    bool said = false;           // why it does not load again is logged (once)
    uint64_t retry_at = 0, last_try = 0, room_since = 0;
};
std::mutex g_img_mutex;
std::vector<Image> g_images;           // handle = index + 1
std::map<std::string, uint32_t> g_image_keys;
std::set<std::string> g_image_refused;  // logged once per path
uint64_t g_image_bytes = 0;             // the RGBA bytes of every loaded picture, and of those being handed to kiln.ui
uint64_t g_image_use = 0;               // counts every use: which picture was used longest ago
std::atomic<uint64_t> g_overlay_frame{0};  // the overlay frame on_frame drew last
uint32_t g_room_freed = 0;              // frames let go for kiln.ui's room recently (their places come back a little later)
uint64_t g_room_freed_ms = 0;
std::atomic<bool> g_reload_pending{false};
std::vector<uint32_t> g_reload_wanted;  // pictures to load again, posted to the disk thread once g_img_mutex is unlocked

// window log lines (see the top of the file)
constexpr int kChangeLines = 20;            // per open window
constexpr uint32_t kModWindowLines = 300;   // per mod and world session
std::string g_logged;                       // the open window's last logged summary (g_win_mutex)
int g_change_lines = 0;                     // its change lines so far (g_win_mutex)
std::mutex g_log_mutex;
std::map<const Mod*, uint32_t> g_log_lines;  // lines per mod since the last world start (g_log_mutex)

void win_log(const Mod* m, const std::string& line) {
    bool last = false;
    {
        std::lock_guard lock(g_log_mutex);
        uint32_t& n = g_log_lines[m];
        if (n > kModWindowLines) return;
        last = ++n > kModWindowLines;
    }
    if (last)
        mod_logf(m, KILN_LOG_INFO, "further window lines of this mod are not logged (more than %u)", kModWindowLines);
    else
        mod_logf(m, KILN_LOG_INFO, "%s", line.c_str());
}

const char* close_reason(uint32_t reason) {
    return reason == EMF_UI_BY_PLAYER ? "by the player"
           : reason == EMF_UI_BY_MOD  ? "by the mod"
                                      : "by Kiln (the world ended, the overlay went off or the mod stopped)";
}

void deliver(Pending& p, EmfWorld* w, bool no_world) {
    if (!p.cb || !p.lifetime) return;
    const auto what = [&p] {
        const std::string label = v26::log_text(p.label, v26::kLogTextLen);
        return "window " + p.window + ": " + (p.kind == EMF_UI_RIGHT_CLICK ? "right click" : "click") + " on " +
               v26::log_text(p.key, v26::kMaxWidgetKeyLen) + (label.empty() ? "" : " \"" + label + "\"");
    };
    if (p.kind == kInput) {
        if (!p.input_cb) return;
        const std::string line = "window " + p.window + ": text \"" + v26::log_text(p.text, v26::kLogTextLen) + "\" in " +
                                 v26::log_text(p.key, v26::kMaxWidgetKeyLen);
        if (p.lifetime->ended.load()) {
            win_log(p.mod, line + " not delivered: the window closed first");
            return;
        }
        win_log(p.mod, line + " delivered");
        struct Call {
            const Pending* p;
            EmfWorld* w;
        } c{&p, w};
        ContextScope scope(p.mod, w, w != nullptr);
        guarded(p.mod, "a window callback",
                [](void* q) {
                    auto* x = static_cast<Call*>(q);
                    x->p->input_cb(x->w, x->p->window.c_str(), x->p->key.c_str(), x->p->text.c_str(), x->p->user);
                },
                &c);
        return;
    }
    if (p.kind == EMF_UI_CLOSED) {
        if (p.lifetime->ended.exchange(true)) return;
        win_log(p.mod, "window " + p.window + " closed " + close_reason(p.reason) + (no_world ? " (no world running)" : ""));
    } else if (p.lifetime->ended.load()) {
        win_log(p.mod, what() + " not delivered: the window closed first");
        return;
    } else {
        win_log(p.mod, what() + " delivered");
    }
    EmfUiEvent e{};
    e.size = sizeof e;
    e.kind = p.kind;
    e.window = p.window.c_str();
    e.key = p.key.c_str();
    e.from_key = "";
    e.reason = p.reason;
    e.flags = no_world ? EMF_UI_NO_WORLD : 0u;
    struct Call {
        EmfUiCallback cb;
        EmfWorld* w;
        const EmfUiEvent* e;
        void* user;
    } c{p.cb, w, &e, p.user};
    ContextScope scope(p.mod, w, w != nullptr);
    guarded(p.mod, "a window callback",
            [](void* q) {
                auto* x = static_cast<Call*>(q);
                x->cb(x->w, x->e, x->user);
            },
            &c);
}

// Queues an event of the open (or just closed) window `r`. A CLOSED without a world of its kind is delivered now.
void post_event_locked(const v26::WindowRequest& r, Mod* m, uint32_t kind, const std::string& key, uint32_t reason,
                       std::vector<Pending>* now, const std::string& label = {}, const std::string& text = {}) {
    Pending p{r.cb, r.user, m, r.id, key, kind, reason, r.world_kind, g_win_lifetime, label, text, r.input_cb};
    if (kind != EMF_UI_CLOSED && g_events.size() >= 256) return;
    if (kind == EMF_UI_CLOSED && !g_api->world(r.world_kind)) now->push_back(std::move(p));
    else g_events.push_back(std::move(p));
}

void run_now(std::vector<Pending>& now) {
    for (auto& p : now) deliver(p, nullptr, true);
}

bool consumer_now() {
    const uint64_t until = g_consumer_until.load(std::memory_order_acquire);
    return until != 0 && now_ms() <= until;
}

// Whether Kiln.Ui draws the open window (lock held): it asked for the game's look and the consumer's claim holds.
// kiln.ui's capture follows: ours while we draw the window, not while the consumer's screen has it.
bool sync_consumer_locked() {
    const bool consumer = g_win && g_win->look == emf::lua::kWindowLookGame && consumer_now();
    if (consumer != g_consumer_draws) {
        g_consumer_draws = consumer;
        g_generation.fetch_add(1, std::memory_order_release);
    }
    const bool capture = g_win.has_value() && !consumer;
    if (capture != g_capture && S.ui) {
        g_capture = capture;
        S.ui->set_capture(capture ? 1u : 0u);
    }
    return consumer;
}

// After the open window was set, replaced or taken away (lock held).
void set_open(bool on) {
    g_open = on;
    g_generation.fetch_add(1, std::memory_order_release);
    if (!S.ui) return;
    sync_consumer_locked();
    ui_refresh_demand();
}

// Closes the open window (lock held); its CLOSED goes into `now` or the queue.
void close_locked(uint32_t reason, std::vector<Pending>* now) {
    if (!g_win) return;
    post_event_locked(*g_win, g_win_mod, EMF_UI_CLOSED, "", reason, now);
    g_win.reset();
    g_win_mod = nullptr;
}

const Image* image_of(uint32_t handle) {
    return handle && handle <= g_images.size() ? &g_images[handle - 1] : nullptr;
}

// A let-go picture is loaded again on kiln-emf's disk thread (post_reloads), never while a frame is drawn, and not more
// often than its retry time allows. g_img_mutex held.
void want_reload_locked(uint32_t handle, uint64_t now) {
    Image& im = g_images[handle - 1];
    if (g_shutdown || !im.released || im.loading || im.gave_up || im.file.empty() || now < im.retry_at) return;
    if (im.last_try && now - im.last_try > v26::kImageIdleMs) im.room_since = 0;  // not asked for a while: a new round of tries
    g_reload_wanted.push_back(handle);
    im.loading = true;
    g_reload_pending = true;
}

void reload_image(uint32_t handle);

// Skip the lock on ordinary frames. Without a disk thread we keep the old limits and never queue a reload.
void post_reloads() {
    if (!g_reload_pending.load()) return;
    std::vector<uint32_t> todo;
    {
        std::lock_guard lock(g_img_mutex);
        todo.swap(g_reload_wanted);
        g_reload_pending = false;
    }
    for (uint32_t h : todo) io_post("loading an EMF picture again", [h] { reload_image(h); });
}

// The picture `icon`, drawn in overlay frame `frame_no`, or null while it has no frames. It counts as used, so it is not let
// go while it shows; one that was let go is wanted again. g_img_mutex held.
const Image* drawn_locked(uint32_t icon, uint64_t frame_no) {
    if (!icon || icon > g_images.size()) return nullptr;
    Image& im = g_images[icon - 1];
    const uint64_t now = now_ms();
    im.used = ++g_image_use;
    im.drawn = true;
    im.drawn_ms = now;
    im.drawn_frame = frame_no;
    if (!im.frames.empty()) return &im;
    want_reload_locked(icon, now);
    return nullptr;
}

// The frame of `icon` to draw in overlay frame `frame_no`, or 0 while it has none. g_img_mutex held (kiln.ui draws the frame
// before any other thread can let go of it).
KilnHandle frame_to_draw_locked(uint32_t icon, uint32_t fps, uint64_t frame_no) {
    const Image* im = drawn_locked(icon, frame_no);
    if (!im) return 0;
    size_t f = 0;
    if (fps && im->frames.size() > 1) f = static_cast<size_t>(frame_no * fps / 60) % im->frames.size();
    return im->frames[f];
}

void draw_picture(uint32_t icon, uint32_t fps, float w, float h, uint64_t frame_no) {
    std::lock_guard lock(g_img_mutex);
    if (const KilnHandle frame = frame_to_draw_locked(icon, fps, frame_no)) S.ui->image(frame, w, h);
    else S.ui->dummy(w, h);
}

uint32_t selected_button_color() {
    KilnUiLookInfo look{};
    look.size = sizeof look;
    if (S.ui->header.size >= offsetof(KilnUiApi, look_info) + sizeof(S.ui->look_info) && S.ui->look_info &&
        S.ui->look_info(&look) == KILN_OK && look.role_count > KILN_UI_ROLE_HEADER)
        return look.roles[KILN_UI_ROLE_HEADER];
    return 0x6e5f3cffu;  // kiln.ui's neutral selected row for tables predating look_info
}

void KILN_CALL on_frame(const KilnUiFrame* fr, void*) {
    std::vector<Pending> now;
    std::string input_line;  // logged after the lock
    Mod* input_mod = nullptr;
    g_overlay_frame = fr->frame;
    std::unique_lock lock(g_win_mutex);
    if (!g_win) return;
    if (sync_consumer_locked()) return;  // Kiln.Ui draws it
    v26::WindowRequest& win = *g_win;
    const float dpi = fr->dpi_scale > 0 ? fr->dpi_scale : 1.0f;
    const float line = 18.0f * dpi;
    const float width = win.width * line;
    float x = (fr->width - width) * 0.5f;
    if (win.place == EMF_UI_PLACE_LEFT) x = fr->width * 0.08f;
    if (win.place == EMF_UI_PLACE_RIGHT) x = fr->width * 0.58f;
    S.ui->set_next_window_pos(x, fr->height * 0.15f, KILN_UI_COND_APPEARING, 0, 0);
    // Keep Kiln's movable, appearing-only placement; newer overlays follow late-arriving content.
    const bool constraints = S.ui->header.size >= offsetof(KilnUiApi, set_next_window_size_constraints) +
                                                    sizeof(S.ui->set_next_window_size_constraints) &&
                             S.ui->set_next_window_size_constraints;
    if (constraints) S.ui->set_next_window_size_constraints(width, 0, width, fr->height * 0.85f);
    else S.ui->set_next_window_size(width, 0, KILN_UI_COND_APPEARING);
    bool open = true;
    const bool right_clicks = ui_has_item_clicked();  // kiln.ui v2
    const std::string title = (win.title.empty() ? win.id : win.title) + "###emf." + win.id;
    if (S.ui->begin(kstr(title), &open, KILN_UI_WINDOW_NO_COLLAPSE |
                                              (constraints ? KILN_UI_WINDOW_ALWAYS_AUTO_RESIZE : 0))) {
        std::optional<uint32_t> selected_color;
        // the detail pane's rows come under the rows here, the actions under those; their ids are apart ("d0", "a0")
        const size_t rows = win.widgets.size(), cards = rows + win.detail.size(), all = cards + win.actions.size();
        bool first = true;  // of its line: nothing to stand beside (a pane's first row, the row after a left-out box)
        int divided = 0;  // the pane whose separator is drawn (with its first row that is shown)
        for (size_t i = 0; i < all; ++i) {
            const int part = i >= cards ? 2 : i >= rows ? 1 : 0;
            const v26::WindowWidget& wd = part == 2 ? win.actions[i - cards] : part == 1 ? win.detail[i - rows] : win.widgets[i];
            if (wd.input) {  // the plain window has no text box
                if (!g_input_logged) {
                    g_input_logged = true;
                    input_line = "window " + win.id + ": the text box " + v26::log_text(wd.key, v26::kMaxWidgetKeyLen) +
                                 " is not shown (the plain window has none)";
                    input_mod = g_win_mod;
                }
                first = !(wd.flags & EMF_UI_SAME_LINE) || first;
                continue;
            }
            if (part != divided) {
                divided = part;
                S.ui->separator();
                first = true;
            }
            if (!first && (wd.flags & EMF_UI_SAME_LINE)) S.ui->same_line(0, -1);
            first = false;
            S.ui->push_id(kstr((part == 2 ? "a" : part == 1 ? "d" : "") + std::to_string(part == 2 ? i - cards : part == 1 ? i - rows : i)));
            const bool off = wd.flags & EMF_UI_DISABLED;
            bool clicked = false;
            std::string shown = wd.text;  // with what only the game look has a place for
            if (wd.type != EMF_UI_HEADING && !wd.subtitle.empty()) shown += (shown.empty() ? "" : " (") + wd.subtitle + (shown.empty() ? "" : ")");
            if (wd.type != EMF_UI_SEPARATOR && !wd.trailing.empty()) shown += (shown.empty() ? "" : ", ") + wd.trailing;
            if (!wd.badge.empty()) shown += (shown.empty() ? "[" : " [") + wd.badge + "]";
            const std::string label = shown.empty() ? " " : shown;
            switch (wd.type) {
                case EMF_UI_TEXT:
                    if (wd.rgba) S.ui->text_colored(wd.rgba, kstr(shown));
                    else if (off || (wd.flags & EMF_UI_DIM)) S.ui->text_disabled(kstr(shown));
                    else S.ui->text_wrapped(kstr(shown));
                    break;
                case EMF_UI_HEADING:
                    S.ui->separator_text(kstr(wd.text));
                    if (wd.icon) draw_picture(wd.icon, wd.fps, line * 6.0f, line * 6.0f, fr->frame);
                    if (!wd.subtitle.empty()) S.ui->text_disabled(kstr(wd.subtitle));
                    break;
                case EMF_UI_BUTTON: {
                    // A selectable claims the rest of the line, including the buttons to its right.
                    // Highlight the button without changing its size, label or hit box.
                    const bool lit = (wd.flags & EMF_UI_SELECTED) &&
                                     S.ui->header.size >= offsetof(KilnUiApi, pop_color) + sizeof(S.ui->pop_color) &&
                                     S.ui->push_color && S.ui->pop_color;
                    if (lit) {
                        if (!selected_color) selected_color = selected_button_color();
                        S.ui->push_color(KILN_UI_COLOR_BUTTON, *selected_color);
                    }
                    clicked = S.ui->button(kstr(label), 0, 0);
                    if (lit) S.ui->pop_color(1);
                    break;
                }
                case EMF_UI_ROW: {
                    std::string row = label;
                    if (wd.icon) {
                        draw_picture(wd.icon, wd.fps, line, line, fr->frame);
                        S.ui->same_line(0, -1);
                    }
                    clicked = S.ui->selectable(kstr(row), (wd.flags & EMF_UI_SELECTED) != 0);
                    break;
                }
                case EMF_UI_SLOT: {
                    std::string s = (wd.flags & EMF_UI_LOCKED) ? "[locked]" : (wd.flags & EMF_UI_EMPTY) ? "" : label;
                    if (wd.count) s += " x" + std::to_string(wd.count);
                    const float side = line * 3.2f;
                    std::lock_guard il(g_img_mutex);
                    if (const KilnHandle pic = frame_to_draw_locked(wd.icon, wd.fps, fr->frame))
                        clicked = S.ui->image_button(kstr("slot"), pic, side, side);
                    else
                        clicked = S.ui->button(kstr(s.empty() ? " " : s), side, side);
                    break;
                }
                case EMF_UI_BAR:
                    S.ui->progress_bar(static_cast<float>(wd.value) / 1000.0f, -1, 0, kstr(shown));
                    break;
                case EMF_UI_SEPARATOR:
                    if (wd.text.empty() && wd.trailing.empty()) S.ui->separator();
                    else S.ui->separator_text(kstr(wd.text + (wd.trailing.empty() ? "" : (wd.text.empty() ? "" : ": ") + wd.trailing)));
                    break;
                case EMF_UI_IMAGE: {
                    float h = (wd.height > 0 ? wd.height : 6.0f) * line, w = h;
                    {
                        std::lock_guard il(g_img_mutex);
                        if (const Image* im = image_of(wd.icon); im && im->h)
                            w = std::min(width - 2 * line, h * static_cast<float>(im->w) / static_cast<float>(im->h));
                    }
                    if (wd.key.empty() || off) {
                        draw_picture(wd.icon, wd.fps, w, h, fr->frame);
                    } else {
                        std::lock_guard il(g_img_mutex);
                        if (const KilnHandle pic = frame_to_draw_locked(wd.icon, wd.fps, fr->frame))
                            clicked = S.ui->image_button(kstr("pic"), pic, w, h);
                        else
                            S.ui->dummy(w, h);
                    }
                    break;
                }
                default: break;
            }
            // before the tooltip: it is asked of the widget drawn last
            const bool right = right_clicks && !off && !wd.key.empty() && v26::widget_takes_clicks(wd.type) &&
                               S.ui->is_item_clicked(KILN_UI_MOUSE_RIGHT);
            if (!wd.tooltip.empty() && S.ui->is_item_hovered()) S.ui->set_tooltip(kstr(wd.tooltip));
            if (clicked && !off && !wd.key.empty() && v26::widget_takes_clicks(wd.type))
                post_event_locked(win, g_win_mod, EMF_UI_CLICK, wd.key, 0, &now, wd.text);
            if (right) post_event_locked(win, g_win_mod, EMF_UI_RIGHT_CLICK, wd.key, 0, &now, wd.text);
            S.ui->pop_id();
        }
    }
    S.ui->end();
    if (!open) {
        close_locked(EMF_UI_BY_PLAYER, &now);
        set_open(false);
    }
    lock.unlock();
    if (!input_line.empty()) win_log(input_mod, input_line);
    post_reloads();
    run_now(now);
}

bool KILN_CALL on_key(const KilnUiKey* k, void*) {
    if (!g_open || !k || !k->down || k->repeat || k->text_input || mod_keys_blocked(S.ui)) return false;
    std::vector<Pending> now;
    {
        std::lock_guard lock(g_win_mutex);
        if (!g_win || sync_consumer_locked()) return false;  // Kiln.Ui owns Esc and close_key while its screen draws the window
        if (k->vk != 0x1B && (!g_win->close_vk || k->vk != g_win->close_vk)) return false;
        close_locked(EMF_UI_BY_PLAYER, &now);
        set_open(false);
    }
    run_now(now);
    return true;
}

bool ensure_ui() {
    std::lock_guard lock(g_ui_mutex);
    if (!S.ui || g_shutdown) return false;
    if (!g_frame && S.ui->subscribe_frame(g_owner, &on_frame, nullptr, &g_frame) != KILN_OK) g_frame = 0;
    if (!g_key && S.ui->subscribe_key(g_owner, &on_key, nullptr, &g_key) != KILN_OK) g_key = 0;
    return g_frame != 0 && g_key != 0;
}

const char* no_overlay() {
    return g_side == KILN_SIDE_SERVER ? "a dedicated server has no overlay (keep chat commands for players)"
                                      : "the in-game overlay is off (kiln.ui is not available)";
}

bool window_open(Mod* m, const EmfWindowDef* def, const v26::WindowLookIn* more) {
    v26::WindowRequest r;
    r.mod = m ? m->id : "?";
    std::string why;
    if (!v26::copy_window_def(def, false, &r, &why)) return refuse(m, "window_open", why.c_str()), false;
    if (more && !v26::copy_window_look(more, def->count, false, &r, &why)) return refuse(m, "window_open", why.c_str()), false;
    if (g_side == KILN_SIDE_SERVER || !S.ui || !ensure_ui()) return refuse(m, "window_open", no_overlay(), true), false;
    if (wheel_is_open()) return refuse(m, "window_open", "a wheel is open", true), false;
    if (!g_api->world(r.world_kind))
        return refuse(m, "window_open",
                      r.world_kind == EMF_WORLD_SERVER
                          ? "no server world runs (in someone else's game pass EMF_WORLD_CLIENT): its events would never come"
                          : "no client world runs: its events would never come"),
               false;
    std::vector<Pending> now;
    std::string line;
    {
        std::lock_guard lock(g_win_mutex);
        std::erase_if(g_targets, [](const Pending& p) { return p.lifetime->ended.load(); });
        if (g_targets.size() >= 256) return refuse(m, "window_open", "too many windows awaiting CLOSED"), false;
        if (g_win && (g_win->id != r.id || g_win_mod != m))
            return refuse(m, "window_open", ("another window is open (" + g_win->id + ")").c_str()), false;
        if (g_win) close_locked(EMF_UI_BY_MOD, &now);
        if (g_shutdown || g_stopping[r.world_kind]) return false;
        g_win = std::move(r);
        g_win_mod = m;
        g_win_lifetime = std::make_shared<WindowLifetime>();
        g_targets.push_back({g_win->cb, g_win->user, m, g_win->id, "", EMF_UI_CLOSED, EMF_UI_BY_CORE, g_win->world_kind, g_win_lifetime, ""});
        if (++g_serial == 0) ++g_serial;
        g_input_logged = false;
        set_open(true);
        g_logged = v26::window_log_summary(*g_win);
        g_change_lines = 0;
        line = "window " + g_win->id + " opened: " + g_logged;
    }
    run_now(now);  // the replaced window's CLOSED (and its line) first
    win_log(m, line);
    return true;
}

bool api_window_open(const EmfWindowDef* def) { return window_open(caller_mod(_ReturnAddress()), def, nullptr); }

bool window_update(Mod* m, const EmfWindowDef* def, const v26::WindowLookIn* more) {
    v26::WindowRequest r;
    std::string why;
    if (!v26::copy_window_def(def, true, &r, &why)) return refuse(m, "window_update", why.c_str()), false;
    if (more && !v26::copy_window_look(more, def->count, true, &r, &why)) return refuse(m, "window_update", why.c_str()), false;
    std::string line;
    {
        std::lock_guard lock(g_win_mutex);
        if (!g_win || g_win->id != r.id || g_win_mod != m) return false;  // not open (the player closed it): no log, never reopened
        r.cb = g_win->cb;
        r.user = g_win->user;
        r.mod = g_win->mod;
        // The event target belongs to window_open. Window::update rebuilds the definition
        // with world_kind zero even when only the client world is running.
        r.world_kind = g_win->world_kind;
        r.input_cb = g_win->input_cb;
        for (const auto* pane : {&r.widgets, &r.detail})
            for (const v26::WindowWidget& x : *pane)
                if (x.input && !r.input_cb) return refuse(m, "window_update", "a text box in a window opened without an input callback"), false;
        if (g_change_lines <= kChangeLines) {
            std::string summary = v26::window_log_summary(r);
            if (summary != g_logged) {
                line = ++g_change_lines > kChangeLines
                           ? "window " + r.id + ": further changes of this window are not logged (more than " +
                                 std::to_string(kChangeLines) + ")"
                           : "window " + r.id + " changed: " + summary;
                g_logged = std::move(summary);
            }
        }
        g_win = std::move(r);
        g_generation.fetch_add(1, std::memory_order_release);
        sync_consumer_locked();  // the look may have changed
    }
    if (!line.empty()) win_log(m, line);
    return true;
}

bool api_window_update(const EmfWindowDef* def) { return window_update(caller_mod(_ReturnAddress()), def, nullptr); }

// ---- kiln.emf.window: the Lua host's table ----
uint32_t look_looks() {
    const bool shown = g_side != KILN_SIDE_SERVER && S.ui && !g_shutdown && consumer_now();
    return emf::lua::kWindowLooksGame | (shown ? emf::lua::kWindowLooksGameShown : 0u);
}
bool look_open(const EmfWindowDef* def, const emf::lua::WindowLookDef* more) {
    Mod* m = caller_mod(_ReturnAddress());
    if (!more) return refuse(m, "window_open", "no look definition"), false;
    return window_open(m, def, reinterpret_cast<const v26::WindowLookIn*>(more));
}
bool look_update(const EmfWindowDef* def, const emf::lua::WindowLookDef* more) {
    Mod* m = caller_mod(_ReturnAddress());
    if (!more) return refuse(m, "window_update", "no look definition"), false;
    return window_update(m, def, reinterpret_cast<const v26::WindowLookIn*>(more));
}
const emf::lua::WindowLookApi g_look_api{sizeof(emf::lua::WindowLookApi), 1, &look_looks, &look_open, &look_update};

// ---- kiln.emf.window: Kiln.Ui's service ----
uint32_t KILN_CALL service_generation() { return g_generation.load(std::memory_order_acquire); }

void KILN_CALL service_claim(uint32_t on) {
    const uint64_t now = now_ms();
    const uint64_t next = on ? now + KILN_EMF_WINDOW_CLAIM_MS : 0;
    const uint64_t prev = g_consumer_until.exchange(next, std::memory_order_acq_rel);
    const bool was_on = prev != 0 && now <= prev;
    if ((on != 0) != was_on) g_generation.fetch_add(1, std::memory_order_release);  // the snapshot's `open` moves with the claim
}

KilnResult KILN_CALL service_snapshot(KilnEmfWindowSnapshot* io) {
    if (!io || io->size < sizeof(KilnEmfWindowSnapshot) || (io->item_capacity && !io->items) || (io->text_capacity && !io->text))
        return KILN_ERR_INVALID_ARGUMENT;
    std::lock_guard lock(g_win_mutex);
    const bool consumer = sync_consumer_locked();  // before the generation: its change moves it
    io->generation = g_generation.load(std::memory_order_acquire);
    io->open = io->serial = io->close_vk = io->reserved = io->item_count = io->text_used = 0;
    io->id = io->title = io->counter = KilnEmfWindowText{};
    if (!consumer) return KILN_OK;
    const v26::WindowRequest& w = *g_win;
    uint64_t text = w.id.size() + w.title.size() + w.counter.size();
    for (const auto* pane : {&w.widgets, &w.detail, &w.actions})
        for (const v26::WindowWidget& x : *pane)
            text += x.key.size() + x.text.size() + x.tooltip.size() + x.subtitle.size() + x.trailing.size() + x.badge.size() + x.hint.size();
    io->item_count = static_cast<uint32_t>(w.widgets.size() + w.detail.size() + w.actions.size());
    io->text_used = static_cast<uint32_t>(text);
    if (io->item_count > io->item_capacity || io->text_used > io->text_capacity) return KILN_ERR_BUFFER_TOO_SMALL;
    uint32_t at = 0;
    const auto put = [&](const std::string& s) {
        KilnEmfWindowText t{at, static_cast<uint32_t>(s.size())};
        if (!s.empty()) std::memcpy(io->text + at, s.data(), s.size());
        at += t.length;
        if (!t.length) t.offset = 0;
        return t;
    };
    io->open = 1;
    io->serial = g_serial;
    io->close_vk = w.close_vk;
    io->id = put(w.id);
    io->title = put(w.title);
    io->counter = put(w.counter);
    uint32_t n = 0;
    for (const auto* pane : {&w.widgets, &w.detail, &w.actions})
        for (const v26::WindowWidget& x : *pane) {
            KilnEmfWindowItem& o = io->items[n++];
            o = KilnEmfWindowItem{};
            o.type = x.type;
            o.flags = x.flags | (x.input ? KILN_EMF_WINDOW_ITEM_INPUT : 0u);
            o.count = x.count;
            o.value = x.value;
            o.rgba = x.rgba;
            o.icon = x.icon;
            o.fps = x.fps;
            o.max = x.max;
            o.height = x.height;
            o.pane = pane == &w.actions ? KILN_EMF_WINDOW_PANE_ACTIONS : pane == &w.detail ? KILN_EMF_WINDOW_PANE_DETAIL : KILN_EMF_WINDOW_PANE_ROWS;
            o.key = put(x.key);
            o.text = put(x.text);
            o.tooltip = put(x.tooltip);
            o.subtitle = put(x.subtitle);
            o.trailing = put(x.trailing);
            o.badge = put(x.badge);
            o.hint = put(x.hint);
        }
    return KILN_OK;
}

KilnResult KILN_CALL service_event(uint32_t serial, uint32_t kind, KilnStr key, KilnStr text) {
    if (kind != EMF_UI_CLICK && kind != EMF_UI_RIGHT_CLICK && kind != EMF_UI_CLOSED && kind != kInput) return KILN_ERR_INVALID_ARGUMENT;
    if ((key.len && !key.ptr) || (text.len && !text.ptr) || key.len > v26::kMaxWidgetKeyLen || text.len > 4096)
        return KILN_ERR_INVALID_ARGUMENT;
    std::vector<Pending> now;
    {
        std::lock_guard lock(g_win_mutex);
        if (g_shutdown || !g_win || serial != g_serial || g_win->look != emf::lua::kWindowLookGame) return KILN_ERR_NOT_FOUND;
        if (kind == EMF_UI_CLOSED) {
            close_locked(EMF_UI_BY_PLAYER, &now);
            set_open(false);
        } else {
            const std::string k(key.ptr ? key.ptr : "", key.len);
            const v26::WindowWidget* wd = v26::window_event_widget(*g_win, k, kind == kInput);
            if (!wd) return KILN_ERR_NOT_FOUND;
            if (kind == kInput)
                post_event_locked(*g_win, g_win_mod, kInput, k, 0, &now, {},
                                  v26::input_text(std::string_view(text.ptr ? text.ptr : "", text.len), wd->max));
            else
                post_event_locked(*g_win, g_win_mod, kind, k, 0, &now, wd->text);
        }
    }
    run_now(now);
    return KILN_OK;
}

uint32_t KILN_CALL service_image(uint32_t icon, uint32_t frame, uint64_t* out_handle, uint32_t* out_width, uint32_t* out_height) {
    if (out_handle) *out_handle = 0;
    if (out_width) *out_width = 0;
    if (out_height) *out_height = 0;
    uint32_t frames = 0;
    {
        std::lock_guard lock(g_img_mutex);
        // Kiln.Ui asks as it draws: the picture counts as shown, as in a window kiln-emf draws itself
        const Image* im = g_shutdown ? nullptr : drawn_locked(icon, g_overlay_frame.load());
        if (im) {
            if (out_handle) *out_handle = im->frames[frame % im->frames.size()];
            if (out_width) *out_width = im->w;
            if (out_height) *out_height = im->h;
            frames = static_cast<uint32_t>(im->frames.size());
        }
    }
    post_reloads();  // on_frame does not get there for a window Kiln.Ui draws
    return frames;
}

const KilnEmfWindowApi g_window_service = {{sizeof(KilnEmfWindowApi), KILN_EMF_WINDOW_VERSION}, &service_generation,
                                           &service_snapshot, &service_claim, &service_event, &service_image};

bool api_window_close(const char* id) {
    if (!id || strnlen(id, v26::kMaxWindowIdLen + 1) > v26::kMaxWindowIdLen) return false;
    Mod* m = caller_mod(_ReturnAddress());
    std::vector<Pending> now;
    {
        std::lock_guard lock(g_win_mutex);
        if (!g_win || g_win->id != id || g_win_mod != m) return false;
        close_locked(EMF_UI_BY_MOD, &now);
        set_open(false);
    }
    run_now(now);
    return true;
}

// ============================================================================================= v26 ===========
std::filesystem::path mod_folder(const void* return_address) {
    HMODULE h = nullptr;
    if (GetModuleHandleExW(GET_MODULE_HANDLE_EX_FLAG_FROM_ADDRESS | GET_MODULE_HANDLE_EX_FLAG_UNCHANGED_REFCOUNT,
                           static_cast<LPCWSTR>(return_address), &h)) {
        wchar_t p[MAX_PATH] = L"";
        if (GetModuleFileNameW(h, p, MAX_PATH)) return std::filesystem::path(p).parent_path();
    }
    return P.emf / L"mods";
}

// A picture's frames, decoded by kiln-emf (png_decode.h, kiln#498): kiln.ui gets their pixels, so a broken file is named
// before any other picture is let go for it, and a 0 from kiln.ui only means that it has no room.
struct Decoded {
    std::vector<std::vector<uint8_t>> frames;  // RGBA
    uint32_t w = 0, h = 0;
    uint64_t bytes = 0;
};

// Decode one file at a time, without g_img_mutex. Keep the pixels but never 64 encoded files of up to 64 MB each.
// Nothing is evicted or charged until every frame has decoded.
bool decode_image(const std::filesystem::path& file, Decoded* out, std::string* why) try {
    auto refused = [&](const std::string& w) { *why = w; return false; };
    std::vector<std::filesystem::path> files;
    std::error_code ec;
    if (std::filesystem::is_directory(file, ec)) {
        std::filesystem::directory_iterator it(file, ec), end;
        while (!ec && it != end) {
            if (lower(to_utf8(it->path().extension().wstring())) == ".png") files.push_back(it->path());
            if (files.size() > v26::kMaxImageFrames) return refused("more than 64 frames");
            it.increment(ec);
        }
        if (ec) return refused("the folder could not be read");
        std::sort(files.begin(), files.end());
        if (files.empty()) return refused("the folder has no .png files");
        if (files.size() > v26::kMaxImageFrames) return refused("more than 64 frames");
    } else if (std::filesystem::is_regular_file(file, ec)) {
        files.push_back(file);
    } else {
        return refused("no such file or folder");
    }
    Decoded d;
    d.frames.resize(files.size());
    for (size_t i = 0; i < files.size(); ++i) {
        if (g_shutdown) return false;
        std::string data;
        uint32_t w = 0, h = 0;
        std::ifstream input(files[i], std::ios::binary);
        char chunk[8192];
        while (input) {
            input.read(chunk, sizeof chunk);
            if (data.size() + static_cast<size_t>(input.gcount()) > v26::kMaxImageBytes) return refused("PNG file exceeds 64 MB");
            data.append(chunk, static_cast<size_t>(input.gcount()));
        }
        if (!input.eof() || !v26::png_size(reinterpret_cast<const uint8_t*>(data.data()), data.size(), &w, &h))
            return refused(path_utf8(files[i].filename()) + " is not a PNG");
        if (w > v26::kMaxImageSide || h > v26::kMaxImageSide) return refused("larger than 512 x 512 pixels");
        if (d.w && (w != d.w || h != d.h)) return refused("its frames are not all the same size");
        d.w = w;
        d.h = h;
        d.bytes += uint64_t{w} * h * 4;
        if (d.bytes > v26::kMaxImageBytes) return refused("the 64 MB for pictures are used up");
        if (!png_rgba(reinterpret_cast<const uint8_t*>(data.data()), data.size(), v26::kMaxImageSide, &d.frames[i], &w, &h) ||
            w != d.w || h != d.h)
            return refused(path_utf8(files[i].filename()) + " could not be decoded");
    }
    *out = std::move(d);
    return true;
} catch (const std::bad_alloc&) {
    *why = "out of memory";
    return false;
}

bool can_load_pixels() {
    return S.ui && S.ui->header.size >= offsetof(KilnUiApi, image_load_rgba) + sizeof(S.ui->image_load_rgba) &&
           S.ui->image_load_rgba;
}

// Hands the frames to kiln.ui, which copies the pixels (no lock held). False when kiln.ui had no room for one: the frames
// handed over before it are freed again, and *placed says how many there were.
bool upload(Decoded& d, std::vector<KilnHandle>* out, size_t* placed) {
    out->clear();
    *placed = 0;
    try {
        out->reserve(d.frames.size());  // no allocation between receiving a handle and recording it
        for (auto& px : d.frames) {
            if (g_shutdown) break;
            const KilnHandle h = S.ui->image_load_rgba(g_owner, px.data(), d.w, d.h);
            if (!h) break;
            out->push_back(h);
            std::vector<uint8_t>().swap(px);  // kiln.ui now holds its own copy
        }
        if (out->size() == d.frames.size()) return true;
    } catch (const std::bad_alloc&) {
        // Same rollback as kiln.ui reporting no memory.
    }
    *placed = out->size();
    for (auto x : *out) S.ui->image_free(x);
    out->clear();
    return false;
}

// Lets go of a picture: its frames are freed, its handle stays, and it loads again when drawn. g_img_mutex held.
void release_locked(uint32_t handle) {
    Image& im = g_images[handle - 1];
    for (auto h : im.frames) S.ui->image_free(h);
    im.frames.clear();
    g_image_bytes -= std::min(g_image_bytes, im.bytes);
    im.bytes = 0;
    im.released = true;
    im.gave_up = false;
    im.retry_at = im.room_since = 0;
}

// What images_to_release needs to know of every picture. `self` is the one being loaded. g_img_mutex held.
std::vector<v26::ImageUse> uses_locked(uint32_t self) {
    const uint64_t now = now_ms(), frame = g_overlay_frame.load();
    const bool open = g_open.load();  // frames are only counted while a window is open: otherwise none of ours is drawn
    std::vector<v26::ImageUse> out;
    out.reserve(g_images.size());
    for (size_t i = 0; i < g_images.size(); ++i) {
        const Image& im = g_images[i];
        v26::ImageUse u;
        u.handle = static_cast<uint32_t>(i + 1);
        u.used = im.used;
        u.bytes = im.bytes;
        u.frames = static_cast<uint32_t>(im.frames.size());
        u.shown = im.drawn && (now - im.drawn_ms < v26::kImageIdleMs || (open && frame - im.drawn_frame < v26::kImageIdleFrames));
        u.lent = im.lent || !im.markers.expired();
        u.busy = u.handle == self || im.loading || im.resolving || !im.pending.empty();
        u.reloadable = !im.file.empty();
        out.push_back(u);
    }
    return out;
}

// Lets go of the pictures used longest ago until `bytes` more fit in the 64 MB and kiln.ui has places for `frames` more.
// False, and nothing let go, when those that may go are not enough. g_img_mutex held.
bool make_room_locked(uint64_t bytes, uint32_t frames, uint32_t self) {
    if (!io_threaded()) return false;  // io_post would read and decode on the render or tick thread
    const auto victims = v26::images_to_release(uses_locked(self), bytes, frames);
    if (victims.empty()) return false;
    // Even a picture freed for bytes can still occupy its slots until the last GPU draw finishes.
    const uint64_t now = now_ms();
    if (now - g_room_freed_ms >= v26::kImageIdleMs) g_room_freed = 0;
    g_room_freed_ms = now;
    for (uint32_t h : victims) {
        g_room_freed += static_cast<uint32_t>(g_images[h - 1].frames.size());
        release_locked(h);
    }
    return true;
}

// Makes room for `bytes` in the 64 MB and reserves them. False: the pictures that may go are not enough. g_img_mutex held.
bool reserve_locked(uint64_t bytes, uint32_t self) {
    const uint64_t left = v26::kMaxImageBytes - std::min(g_image_bytes, v26::kMaxImageBytes);
    if (bytes > left && !make_room_locked(bytes - left, 0, self)) return false;
    g_image_bytes += bytes;
    return true;
}

// Whether `bytes` could be made to fit now, without letting go of anything yet. g_img_mutex held.
bool could_fit_locked(uint64_t bytes, uint32_t self) {
    const uint64_t left = v26::kMaxImageBytes - std::min(g_image_bytes, v26::kMaxImageBytes);
    return bytes <= left || !v26::images_to_release(uses_locked(self), bytes - left, 0).empty();
}

// kiln.ui had no room for `need` more frames: lets go of pictures for them, unless those let go for a try a moment ago
// cover them (their places come back after the frames still drawing them). g_img_mutex held.
void no_room_locked(uint32_t need, uint32_t self) {
    const uint64_t now = now_ms();
    const uint32_t recent = now - g_room_freed_ms < v26::kImageIdleMs ? g_room_freed : 0;
    if (recent < need) make_room_locked(0, need - recent, self);
}

// The picture's frames are in kiln.ui. g_img_mutex held.
void loaded_locked(Image& im, std::vector<KilnHandle>&& frames, uint64_t bytes) {
    g_room_freed -= std::min<uint32_t>(g_room_freed, static_cast<uint32_t>(frames.size()));
    im.frames = std::move(frames);
    im.bytes = im.want_bytes = bytes;
    im.used = ++g_image_use;
    im.released = im.gave_up = false;
    im.retry_at = im.room_since = 0;
}

// kiln.ui had no room (a moment after other pictures were let go, other mods' pictures, or no memory): the picture keeps
// its handle and tries again when drawn, for a few seconds, then says so once. g_img_mutex held.
void wait_for_room_locked(Image& im) {
    const uint64_t now = now_ms();
    im.released = true;
    im.last_try = now;
    if (!im.room_since) im.room_since = now;
    if (now - im.room_since < v26::kImageGiveUpMs) {
        im.retry_at = now + v26::kImageRetryMs;
        return;
    }
    im.gave_up = true;
    if (!std::exchange(im.said, true))
        logf(KILN_LOG_WARN, "EMF: image_load('%s'): kiln.ui has no room for it (other pictures fill it, or memory ran out); it draws "
             "nothing until image_load asks for it again", im.name.c_str());
}

// Why a let-go picture does not load again, logged once. g_img_mutex held.
void cannot_reload_locked(Image& im, const std::string& why) {
    if (!std::exchange(im.said, true))
        logf(KILN_LOG_WARN, "EMF: image_load('%s') could not be loaded again: %s", im.name.c_str(), why.c_str());
}

// Loads a let-go picture again, on kiln-emf's disk thread (post_reloads).
void reload_image(uint32_t handle) {
    std::filesystem::path file;
    {
        std::lock_guard lock(g_img_mutex);
        if (g_shutdown || !handle || handle > g_images.size()) return;
        Image& im = g_images[handle - 1];
        if (!im.loading) return;
        if (!im.released || !im.frames.empty()) {
            im.loading = false;
            return;
        }
        im.last_try = now_ms();
        if (im.want_bytes && !could_fit_locked(im.want_bytes, handle)) {
            // the pictures on the screen or lent hold the 64 MB: not read again until they may have changed
            im.loading = false;
            im.retry_at = im.last_try + v26::kImageIdleMs;
            cannot_reload_locked(im, "the 64 MB for pictures are used up (by pictures on the screen or lent to markers)");
            return;
        }
        file = im.file;
    }
    Decoded d;
    std::string why;
    const bool decoded = decode_image(file, &d, &why);
    {
        std::lock_guard lock(g_img_mutex);
        if (g_shutdown) return;
        Image& im = g_images[handle - 1];
        if (!decoded || !reserve_locked(d.bytes, handle)) {
            im.loading = false;
            if (decoded) {
                // the pictures on the screen or lent hold the 64 MB: tried again when drawn once they may have changed
                why = "the 64 MB for pictures are used up (by pictures on the screen or lent to markers)";
                im.retry_at = now_ms() + v26::kImageIdleMs;
            } else {
                im.gave_up = true;  // its file changed or went away: until image_load asks again
            }
            cannot_reload_locked(im, why);
            return;
        }
    }
    std::vector<KilnHandle> frames;
    size_t placed = 0;
    const bool ok = upload(d, &frames, &placed);
    std::lock_guard lock(g_img_mutex);
    if (g_shutdown) {
        for (auto h : frames) S.ui->image_free(h);
        return;
    }
    Image& im = g_images[handle - 1];
    im.loading = false;
    if (ok) {
        loaded_locked(im, std::move(frames), d.bytes);
        return;
    }
    g_image_bytes -= std::min(g_image_bytes, d.bytes);
    no_room_locked(static_cast<uint32_t>(d.frames.size() - placed), handle);
    wait_for_room_locked(im);
}

std::filesystem::path portrait_folder(const std::string& key) { return P.emf / L"cache" / L"portraits" / to_wide(key); }

// Loads the frames of every handle handed out while its portrait was being drawn. Runs on the portrait worker when the
// drawing finishes (or the disk thread if registration lost the race). Each pending handle is claimed once.
void resolve_portraits() {
    std::vector<std::pair<uint32_t, std::string>> todo;
    {
        std::lock_guard lock(g_img_mutex);
        if (g_shutdown) return;
        for (size_t i = 0; i < g_images.size(); ++i)
            if (!g_images[i].pending.empty() && !portraits_drawing(g_images[i].pending)) {
                todo.emplace_back(static_cast<uint32_t>(i + 1), std::exchange(g_images[i].pending, {}));
                g_images[i].resolving = true;
            }
    }
    for (const auto& [handle, key] : todo) {
        Decoded d;
        std::string why;
        const bool ok = decode_image(portrait_folder(key), &d, &why);
        bool reserved = false, uploaded = false;
        std::vector<KilnHandle> frames;
        size_t placed = 0;
        if (ok) {
            std::lock_guard lock(g_img_mutex);
            if (g_shutdown) return;
            reserved = reserve_locked(d.bytes, handle);
        }
        if (reserved) uploaded = upload(d, &frames, &placed);
        std::lock_guard lock(g_img_mutex);
        if (g_shutdown) {
            for (auto h : frames) S.ui->image_free(h);
            return;
        }
        Image& im = g_images[handle - 1];
        im.resolving = false;
        if (ok) {
            im.w = d.w;
            im.h = d.h;
        }
        if (uploaded) {
            loaded_locked(im, std::move(frames), d.bytes);
            continue;
        }
        if (ok) im.want_bytes = d.bytes;
        if (reserved) {  // kiln.ui had no room: the handle stays and loads a little later, when drawn
            g_image_bytes -= std::min(g_image_bytes, d.bytes);
            if (io_threaded()) {
                no_room_locked(static_cast<uint32_t>(d.frames.size() - placed), handle);
                wait_for_room_locked(im);
                continue;
            }
            why = "kiln.ui has no room and the disk thread did not start";
        }
        if (ok && io_threaded()) {
            // the pictures on the screen or lent hold the 64 MB: the handle stays and tries again when drawn, so the mod
            // does not get a new handle (one of the 128) on every image_load
            im.released = true;
            im.retry_at = now_ms() + v26::kImageIdleMs;
            why = "the 64 MB for pictures are used up";
        } else {
            if (ok && !reserved) why = "the 64 MB for pictures are used up";
            // The handle stays valid and draws nothing. A later image_load of the key tries again with a new handle.
            g_image_keys.erase("portrait:" + key);
        }
        if (g_image_refused.insert("portrait:" + key).second)
            logf(KILN_LOG_WARN, "EMF: image_load('portrait:%s') refused after drawing: %s", key.c_str(), why.c_str());
    }
}

uint32_t api_image_load(const char* path) {
    Mod* m = caller_mod(_ReturnAddress());
    if (!path || !*path) return 0;
    const size_t length = strnlen(path, 32768);
    if (length == 32768) return refuse(m, "image_load", "path is too long", true), 0;
    const std::string p(path, length);
    std::filesystem::path file;
    std::string key, drawing;
    const std::string kPortrait = "portrait:";
    if (p.rfind(kPortrait, 0) == 0) {
        const std::string k = p.substr(kPortrait.size());
        if (!v26::portrait_key_ok(k)) return refuse(m, "image_load", "a portrait key is 1-64 of A-Z a-z 0-9 _ . -", true), 0;
        // first start after a change: the picture may still be drawing on the portrait worker. Only the thread that is
        // loading the mods waits for it; a tick or render thread gets a handle at once that draws nothing until the
        // worker has finished the picture (resolve_portraits).
        if (!portraits_wait(k)) drawing = k;
        file = portrait_folder(k);
        key = p;
    } else {
        const std::filesystem::path w(to_wide(p));
        file = w.is_absolute() || (p.size() > 1 && (p[0] == '\\' || p[0] == '/')) ? w : mod_folder(_ReturnAddress()) / w;
        key = lower(path_utf8(file));
    }
    std::unique_lock lock(g_img_mutex);
    if (g_shutdown) return 0;
    // asked again: the same handle; one that gave up waiting for room in kiln.ui tries again when drawn
    auto known = [&]() -> uint32_t {
        const auto it = g_image_keys.find(key);
        if (it == g_image_keys.end()) return 0;
        Image& im = g_images[it->second - 1];
        if (im.resolving) im.shared = true;
        if (im.gave_up) {
            im.gave_up = false;
            im.retry_at = im.room_since = 0;
        }
        return it->second;
    };
    if (const uint32_t h = known()) return h;
    auto refused = [&](const std::string& why) -> uint32_t {
        if (g_image_refused.insert(key).second) mod_logf(m, KILN_LOG_WARN, "image_load('%s') refused: %s", p.c_str(), why.c_str());
        return 0;
    };
    if (g_side == KILN_SIDE_SERVER || !S.ui) return refused(no_overlay());
    if (!can_load_pixels()) return refused("this kiln.ui cannot take pictures (it has no image_load_rgba; update Kiln)");
    if (g_images.size() >= v26::kMaxImages) return refused("128 pictures are loaded already");
    if (!drawing.empty()) {
        // The worker drops its own lock before calling us. It cannot miss a pending handle added under g_img_mutex
        // after registration. With no disk thread, a portrait already finished follows the normal first-load path.
        portraits_when_drawn(&resolve_portraits);
        if (!io_threaded() && !portraits_drawing(drawing)) drawing.clear();
    }
    if (!drawing.empty()) {
        Image im;
        im.pending = drawing;
        im.name = p;
        im.file = file;
        g_images.push_back(std::move(im));
        const uint32_t handle = static_cast<uint32_t>(g_images.size());
        g_image_keys[key] = handle;
        lock.unlock();
        if (io_threaded() && !portraits_drawing(drawing))
            io_post("loading a finished EMF portrait", &resolve_portraits);
        return handle;
    }
    // decoded and handed to kiln.ui without the lock (a window drawing on the render thread does not wait for it)
    lock.unlock();
    Decoded d;
    std::string why;
    const bool decoded = decode_image(file, &d, &why);
    lock.lock();
    if (g_shutdown) return 0;
    if (const uint32_t h = known()) return h;  // loaded by another thread meanwhile
    if (!decoded) return refused(why);
    if (g_images.size() >= v26::kMaxImages) return refused("128 pictures are loaded already");
    // Publish a pending handle before releasing the lock. A second caller must not reserve and upload the same
    // frames again (or be refused because the first caller has just reserved the last bytes).
    Image initial;
    initial.name = p;
    initial.file = file;
    initial.w = d.w;
    initial.h = d.h;
    initial.want_bytes = d.bytes;
    initial.resolving = true;
    const auto handle = static_cast<uint32_t>(g_images.size() + 1);
    g_images.push_back(std::move(initial));
    bool reserved = false;
    try {
        g_image_keys.emplace(key, handle);
        reserved = reserve_locked(d.bytes, handle);
    } catch (const std::bad_alloc&) {
        // No frames have been handed out. All bookkeeping allocations precede the charge.
    }
    if (!reserved) {
        g_image_keys.erase(key);
        g_images.pop_back();
        return refused("the 64 MB for pictures are used up");
    }
    lock.unlock();
    std::vector<KilnHandle> frames;
    size_t placed = 0;
    const bool ok = upload(d, &frames, &placed);
    lock.lock();
    if (g_shutdown) {
        for (auto h : frames) S.ui->image_free(h);
        return 0;
    }
    Image& im = g_images[handle - 1];
    im.resolving = false;
    if (ok) {
        loaded_locked(im, std::move(frames), d.bytes);
    } else {
        g_image_bytes -= std::min(g_image_bytes, d.bytes);
        if (!io_threaded()) {
            g_image_keys.erase(key);
            if (!im.shared && handle == g_images.size()) g_images.pop_back();
            return refused("kiln.ui has no room and the disk thread did not start");
        }
        no_room_locked(static_cast<uint32_t>(d.frames.size() - placed), handle);
        im.used = ++g_image_use;
        wait_for_room_locked(im);
    }
    return handle;
}

}  // namespace

// True with 0: ask again later. Keep a marker's picture from this request through its next successful edit, including
// the gap between the worker loading the frames and the marker retrying. Canvas snapshots have no corresponding return.
static bool borrow_image(uint32_t icon, KilnHandle* out, std::shared_ptr<MarkerLoan>* loan) {
    *out = 0;
    auto lend_locked = [&](Image& im) {
        if (im.frames.empty()) return !im.pending.empty() || im.resolving || (im.released && !im.gave_up);
        if (!loan) im.lent = true;
        im.used = ++g_image_use;
        *out = im.frames.front();
        return true;
    };
    bool again = false;
    {
        std::lock_guard lock(g_img_mutex);
        if (g_shutdown || !icon || icon > g_images.size()) return false;
        Image& im = g_images[icon - 1];
        if (loan) {
            *loan = im.markers.lock();
            if (!*loan) im.markers = *loan = std::make_shared<MarkerLoan>();
        }
        if (im.frames.empty()) {
            want_reload_locked(icon, now_ms());
            again = !g_reload_wanted.empty();
        }
        if (!again) return lend_locked(im);
    }
    post_reloads();
    std::lock_guard lock(g_img_mutex);
    if (g_shutdown || icon > g_images.size()) return false;
    return lend_locked(g_images[icon - 1]);
}

const KilnEmfWindowApi* window_service() { return &g_window_service; }
const void* window_look_api() { return &g_look_api; }

bool image_native(uint32_t icon, KilnHandle* out) { return borrow_image(icon, out, nullptr); }

bool image_native(uint32_t icon, KilnHandle* out, std::shared_ptr<MarkerLoan>& loan) {
    return borrow_image(icon, out, &loan);
}

#ifdef KEMF_WINDOWS_TEST
// the conformance cases' hooks (tests/conformance/test_api_windows.cpp): no picture at all, and how many frames one holds
bool windows_test_ui_available() {
    return std::unique_lock(g_ui_mutex, std::try_to_lock).owns_lock();
}
uint64_t windows_test_bytes() {
    std::lock_guard lock(g_img_mutex);
    return g_image_bytes;
}
void windows_test_forget_images() {
    g_shutdown = false;
    std::lock_guard lock(g_img_mutex);
    if (S.ui)
        for (const auto& im : g_images)
            for (auto h : im.frames) S.ui->image_free(h);
    g_images.clear();
    g_image_keys.clear();
    g_image_refused.clear();
    g_image_bytes = 0;
    g_image_use = 0;
    g_room_freed = 0;
    g_room_freed_ms = 0;
    g_reload_wanted.clear();
}
size_t windows_test_frames(uint32_t handle) {
    std::lock_guard lock(g_img_mutex);
    const Image* im = image_of(handle);
    return im ? im->frames.size() : 0;
}
#endif

bool windows_want_frame() { return g_open.load(); }

void windows_after_step(EmfWorld* w, uint8_t kind) {
    std::vector<Pending> due;
    {
        std::lock_guard lock(g_win_mutex);
        for (auto it = g_events.begin(); it != g_events.end();) {
            if (it->world_kind == kind) {
                due.push_back(std::move(*it));
                it = g_events.erase(it);
            } else {
                ++it;
            }
        }
    }
    for (auto& p : due) deliver(p, w, false);
    wheel_after_step(w, kind);  // v10: wheel results
}

// Called before Kiln clears the dying world's pointer: never deliver its clicks into a later session.
void windows_world_stopping(uint8_t kind) {
    wheel_world_stopping(kind);
    std::vector<Pending> due;
    {
        std::lock_guard lock(g_win_mutex);
        g_stopping[kind] = true;
        for (auto it = g_events.begin(); it != g_events.end();) {
            if (it->world_kind != kind) { ++it; continue; }
            it = g_events.erase(it);
        }
        for (auto it = g_targets.begin(); it != g_targets.end();) {
            if (it->world_kind != kind) { ++it; continue; }
            due.push_back(std::move(*it));
            it = g_targets.erase(it);
        }
        if (g_win && g_win->world_kind == kind) {
            g_win.reset();
            g_win_mod = nullptr;
            set_open(false);
        }
    }
    run_now(due); // user code may reenter the API
}

void windows_world_started(uint8_t kind) {
    windows_world_stopping(kind); // also discard pending events when an older core missed a stop (and a wheel's)
    {
        std::lock_guard lock(g_log_mutex);
        g_log_lines.clear();  // a new session: its windows are logged again
    }
    {
        std::lock_guard lock(g_win_mutex);
        g_stopping[kind] = false;
    }
    wheel_world_started(kind);
}

void windows_shutdown() {
    g_shutdown = true;
    wheel_shutdown();
    windows_world_stopping(EMF_WORLD_SERVER);
    windows_world_stopping(EMF_WORLD_CLIENT);
    // Close callbacks have now run. Remove marker records borrowing our images before freeing any frame.
    markers_shutdown();
    if (S.ui) {
        KilnHandle frame, key;
        {
            std::lock_guard ui_lock(g_ui_mutex);
            frame = std::exchange(g_frame, 0);
            key = std::exchange(g_key, 0);
        }
        // Unsubscribe drains callbacks. A close callback may reenter ensure_ui, which takes g_ui_mutex.
        if (frame) S.ui->unsubscribe(frame);
        if (key) S.ui->unsubscribe(key);
        std::lock_guard image_lock(g_img_mutex);
        for (const auto& im : g_images) for (auto h : im.frames) S.ui->image_free(h);
        g_images.clear();
        g_image_keys.clear();
        g_image_refused.clear();
        g_image_bytes = 0;
        g_reload_wanted.clear();  // a load again already queued on the disk thread sees g_shutdown and does nothing
    }
}

void fill_windows(EmfApi* t) {
    t->window_open = &api_window_open;
    t->window_update = &api_window_update;
    t->window_close = &api_window_close;
    t->image_load = &api_image_load;
    fill_wheel(t);
}

}  // namespace kemf
