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
//  - Pictures: PNG files (or a folder of PNG frames) decoded by kiln.ui's image_load; EMF's limits (512 x 512, 64
//    frames, 128 pictures, 64 MB) and path rules (the mod's folder, absolute, "portrait:<key>").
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
    bool resolving = false;  // claimed by the worker; still pending for marker retries
    std::string pending;  // a portrait key still being drawn: no frames yet, loaded when the drawing finishes
};
std::mutex g_img_mutex;
std::vector<Image> g_images;           // handle = index + 1
std::map<std::string, uint32_t> g_image_keys;
std::set<std::string> g_image_refused;  // logged once per path
uint64_t g_image_bytes = 0;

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

void draw_picture(uint32_t icon, uint32_t fps, float w, float h, uint64_t frame_no) {
    std::lock_guard lock(g_img_mutex);
    const Image* im = image_of(icon);
    if (!im || im->frames.empty()) {
        S.ui->dummy(w, h);
        return;
    }
    size_t f = 0;
    if (fps && im->frames.size() > 1) f = static_cast<size_t>(frame_no * fps / 60) % im->frames.size();
    S.ui->image(im->frames[f], w, h);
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
                    const Image* im = image_of(wd.icon);
                    if (im && !im->frames.empty()) {
                        const size_t f = wd.fps && im->frames.size() > 1 ? static_cast<size_t>(fr->frame * wd.fps / 60) % im->frames.size() : 0;
                        clicked = S.ui->image_button(kstr("slot"), im->frames[f], side, side);
                    } else {
                        clicked = S.ui->button(kstr(s.empty() ? " " : s), side, side);
                    }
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
                        const Image* im = image_of(wd.icon);
                        if (im && !im->frames.empty()) {
                            const size_t f = wd.fps && im->frames.size() > 1 ? static_cast<size_t>(fr->frame * wd.fps / 60) % im->frames.size() : 0;
                            clicked = S.ui->image_button(kstr("pic"), im->frames[f], w, h);
                        } else {
                            S.ui->dummy(w, h);
                        }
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
    std::lock_guard lock(g_img_mutex);
    const Image* im = image_of(icon);
    if (g_shutdown || !im || im->frames.empty()) return 0;
    if (out_handle) *out_handle = im->frames[frame % im->frames.size()];
    if (out_width) *out_width = im->w;
    if (out_height) *out_height = im->h;
    return static_cast<uint32_t>(im->frames.size());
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

// Decodes a PNG file, or a folder of PNG frames, into `im` (empty on failure; `why` says why). `budget` is how many
// bytes of decoded pixels are left. Touches no shared state but kiln.ui, so it can run without g_img_mutex.
bool decode_image(const std::filesystem::path& file, uint64_t budget, Image* out, uint64_t* out_bytes, std::string* why) {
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
    Image im;
    // Roll back every decoded frame if a later frame is refused (including allocation/I/O exceptions).
    struct Rollback {
        Image& im;
        ~Rollback() { for (auto h : im.frames) S.ui->image_free(h); }
    } rollback{im};
    im.frames.reserve(files.size());
    uint64_t bytes = 0;
    for (const auto& f : files) {
        std::string data;
        uint32_t w = 0, h = 0;
        std::ifstream input(f, std::ios::binary);
        char chunk[8192];
        while (input && data.size() <= v26::kMaxImageBytes) {
            input.read(chunk, sizeof chunk);
            data.append(chunk, static_cast<size_t>(input.gcount()));
        }
        if (data.size() > v26::kMaxImageBytes) return refused("PNG file exceeds 64 MB");
        if (!input.eof() || !v26::png_size(reinterpret_cast<const uint8_t*>(data.data()), data.size(), &w, &h))
            return refused(path_utf8(f.filename()) + " is not a PNG");
        if (w > v26::kMaxImageSide || h > v26::kMaxImageSide) return refused("larger than 512 x 512 pixels");
        if (im.w && (w != im.w || h != im.h)) return refused("its frames are not all the same size");
        im.w = w;
        im.h = h;
        bytes += uint64_t{w} * h * 4;
        if (bytes > budget) return refused("the 64 MB for pictures are used up");
        const KilnHandle hnd = S.ui->image_load(g_owner, data.data(), data.size());
        if (!hnd) return refused("it could not be decoded");
        im.frames.push_back(hnd);
    }
    out->frames = std::move(im.frames);
    out->w = im.w;
    out->h = im.h;
    im.frames.clear();
    *out_bytes = bytes;
    return true;
}

std::filesystem::path portrait_folder(const std::string& key) { return P.emf / L"cache" / L"portraits" / to_wide(key); }

// Loads the frames of every handle handed out while its portrait was being drawn. Runs on the portrait worker when the
// drawing finishes (and on a loading thread that lost the race with it). Each pending handle is claimed once.
void resolve_portraits() {
    std::vector<std::pair<uint32_t, std::string>> todo;
    uint64_t budget = 0;
    {
        std::lock_guard lock(g_img_mutex);
        if (g_shutdown) return;
        for (size_t i = 0; i < g_images.size(); ++i)
            if (!g_images[i].pending.empty() && !portraits_drawing(g_images[i].pending)) {
                todo.emplace_back(static_cast<uint32_t>(i + 1), std::exchange(g_images[i].pending, {}));
                g_images[i].resolving = true;
            }
        budget = v26::kMaxImageBytes - std::min<uint64_t>(g_image_bytes, v26::kMaxImageBytes);
    }
    for (const auto& [handle, key] : todo) {
        Image im;
        uint64_t bytes = 0;
        std::string why;
        const bool ok = decode_image(portrait_folder(key), budget, &im, &bytes, &why);
        std::lock_guard lock(g_img_mutex);
        if (handle <= g_images.size()) g_images[handle - 1].resolving = false;
        if (ok && !g_shutdown && handle <= g_images.size() && g_image_bytes + bytes <= v26::kMaxImageBytes) {
            g_image_bytes += bytes;
            budget -= std::min(budget, bytes);
            g_images[handle - 1].frames = std::move(im.frames);
            g_images[handle - 1].w = im.w;
            g_images[handle - 1].h = im.h;
            continue;
        }
        for (auto h : im.frames) S.ui->image_free(h);
        if (g_shutdown) return;
        if (ok) why = "the 64 MB for pictures are used up";
        // The handle stays valid and draws nothing. A later image_load of the key tries again with a new handle.
        g_image_keys.erase("portrait:" + key);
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
    if (auto it = g_image_keys.find(key); it != g_image_keys.end()) return it->second;
    auto refused = [&](const std::string& why) -> uint32_t {
        if (g_image_refused.insert(key).second) mod_logf(m, KILN_LOG_WARN, "image_load('%s') refused: %s", p.c_str(), why.c_str());
        return 0;
    };
    if (g_side == KILN_SIDE_SERVER || !S.ui) return refused(no_overlay());
    if (g_images.size() >= v26::kMaxImages) return refused("128 pictures are loaded already");
    if (!drawing.empty()) {
        Image im;
        im.pending = drawing;
        g_images.push_back(std::move(im));
        const uint32_t handle = static_cast<uint32_t>(g_images.size());
        g_image_keys[key] = handle;
        lock.unlock();
        portraits_when_drawn(&resolve_portraits);
        if (!portraits_drawing(drawing)) resolve_portraits();  // the worker finished before it saw this handle
        return handle;
    }
    Image im;
    uint64_t bytes = 0;
    std::string why;
    if (!decode_image(file, v26::kMaxImageBytes - std::min<uint64_t>(g_image_bytes, v26::kMaxImageBytes), &im, &bytes, &why))
        return refused(why);
    g_image_bytes += bytes;
    g_images.push_back(std::move(im));
    const uint32_t handle = static_cast<uint32_t>(g_images.size());
    g_image_keys[key] = handle;
    return handle;
}

}  // namespace

// Borrowed until plugin shutdown. Marker icons use the first decoded frame, as EMF does (no fps on a marker).
bool image_native(uint32_t icon, KilnHandle* out) {
    *out = 0;
    std::lock_guard lock(g_img_mutex);
    const Image* im = image_of(icon);
    if (g_shutdown || !im) return false;
    if (!im->frames.empty()) *out = im->frames.front();
    return !im->frames.empty() || !im->pending.empty() || im->resolving;
}

const KilnEmfWindowApi* window_service() { return &g_window_service; }
const void* window_look_api() { return &g_look_api; }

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
        std::lock_guard ui_lock(g_ui_mutex);
        if (g_frame) S.ui->unsubscribe(g_frame);
        if (g_key) S.ui->unsubscribe(g_key);
        g_frame = g_key = 0;
        std::lock_guard image_lock(g_img_mutex);
        for (const auto& im : g_images) for (auto h : im.frames) S.ui->image_free(h);
        g_images.clear();
        g_image_keys.clear();
        g_image_refused.clear();
        g_image_bytes = 0;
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
