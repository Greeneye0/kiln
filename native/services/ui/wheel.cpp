// SPDX-License-Identifier: MIT
// gate: exempt kiln record (the entries a mod hands to wheel_open_tree, read item_size apart; no game memory)
// kiln.ui: the radial wheel (wheel_open / wheel_open_tree / wheel_close / wheel_active in native/core/abi/services/kiln_ui.h).
//  - One wheel at a time. While it is open it counts as a capture (capturing() in ui.h): the game gets no mouse or key
//    presses (releases still reach it), the cursor is free, and the pointer steers the highlight.
//  - The rules (pages, hit test, hold key, tap, cancel, the rings of sub-entries) are wheel_math.h's TreeModel, tested on
//    the host; a wheel without sub-entries is a tree of one ring, which answers as the older Model does. This file feeds it
//    the pointer, the clicks and the mouse wheel from ImGui, and Esc and the hold key's release from the window thread
//    (wheel_on_key), and draws the result.
//  - It is drawn in the middle of the screen on a full-screen ImGui window with no background that sits on top of the other
//    windows, so nothing below it gets the pointer. When no wheel is open none of this runs: build_frame asks one atomic.
//  - The callback runs on the render thread after the wheel was taken out, so it may open another wheel. When the overlay
//    turns off (a Vulkan error or fault) an open wheel is cancelled at the next present (wheel_cancel_undrawable): it could
//    never end otherwise, and the game would keep its input captured.
#include <windows.h>

#include <algorithm>
#include <atomic>
#include <cmath>
#include <cstdarg>
#include <cstdio>
#include <cstring>
#include <memory>
#include <mutex>
#include <set>
#include <string>
#include <vector>

#include "chat_setting.h"
#include "imgui.h"
#include "ui.h"
#include "wheel_math.h"

namespace kui {

std::atomic<bool> g_wheel_active{false};

namespace {

struct Wheel {
    KilnHandle handle = 0;
    KilnOwner owner = 0;
    std::string title;
    std::vector<std::string> items;      // by entry (wheel_open_tree: the index into its array)
    // Outer rings switched off (wheel_open_tree), by entry shown; else empty: the caller's entry, and the labels above it
    std::vector<int32_t> entry_of;
    std::vector<kwheel::FlatGroup> groups;
    uint32_t hold_key = 0;
    KilnUiWheelFn fn = nullptr;
    void* user = nullptr;
    uint64_t opened_ms = 0;
    int rings = 1;                       // the tree's rings: the layout is sized for all of them from the start
    kwheel::TreeModel model;
    // from the window thread
    std::atomic<bool> ready{false};      // armed: the frame may step the model
    std::atomic<bool> escape{false};
    std::atomic<bool> released{false};
    std::atomic<uint64_t> release_ms{0};
    std::atomic<bool> pressed{false};    // the hold key went down: the first down since the last step
    std::atomic<bool> press_repeat{false};
    std::atomic<uint64_t> press_ms{0};
    uint32_t frames = 0;                 // frames drawn (render thread)
    // Held by the render thread while it runs this wheel's callback, so wheel_close(handle) waits only for this
    // wheel's own callback and never blocks on another wheel.
    std::recursive_mutex gate;
};

std::mutex g_mu;  // g_wheel, g_running and tree-truncation warning sets
std::shared_ptr<Wheel> g_wheel;
std::vector<std::shared_ptr<Wheel>> g_running;
std::set<KilnOwner> g_tree_title_warned, g_tree_label_warned;

// In the mod's name in kiln.log, not kiln.ui's: its author reads it.
void warn_for(KilnOwner owner, const char* fmt, ...) {
    char text[256];
    va_list ap;
    va_start(ap, fmt);
    std::vsnprintf(text, sizeof text, fmt, ap);
    va_end(ap);
    if (g_api && g_api->log) g_api->log(owner, KILN_LOG_WARN, KilnStr{text, std::strlen(text)});
}

bool guarded_wheel_fn(KilnUiWheelFn fn, int32_t choice, void* user) {
    __try {
        fn(choice, user);
        return true;
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        return false;
    }
}

float measure(const char* b, const char* e, float size) {
    return b == e ? 0.0f : ImGui::GetFont()->CalcTextSizeA(size, FLT_MAX, 0.0f, b, e).x;  // an empty view may be null
}

ImU32 tint(ImVec4 c, float alpha) {
    c.w *= alpha;
    return ImGui::ColorConvertFloat4ToU32(c);
}

// One ring segment between two clock angles.
void ring_segment(ImDrawList* dl, ImVec2 c, float r0, float r1, float a0, float a1, ImU32 fill, ImU32 line, float thickness) {
    const float p0 = a0 - kwheel::kPi * 0.5f, p1 = a1 - kwheel::kPi * 0.5f;
    dl->PathArcTo(c, r1, p0, p1);
    dl->PathArcTo(c, r0, p1, p0);
    dl->PathFillConcave(fill);
    dl->PathArcTo(c, r1, p0, p1);
    dl->PathArcTo(c, r0, p1, p0);
    dl->PathStroke(line, ImDrawFlags_Closed, thickness);
}

void text_shadowed(ImDrawList* dl, ImVec2 p, ImU32 col, float size, const std::string& s) {
    ImFont* f = ImGui::GetFont();
    dl->AddText(f, size, ImVec2(p.x + 1, p.y + 1), IM_COL32(0, 0, 0, 170), s.data(), s.data() + s.size());
    dl->AddText(f, size, p, col, s.data(), s.data() + s.size());
}

// A line of text centred on x, top at y; returns its height.
float text_centered(ImDrawList* dl, float x, float y, ImU32 col, float size, const std::string& s) {
    if (s.empty()) return 0;
    const float w = measure(s.data(), s.data() + s.size(), size);
    text_shadowed(dl, ImVec2(x - w * 0.5f, y), col, size, s);
    return size;
}

// The labels of the ring of a wheel without sub-entries fit this wide.
float label_width(float mid_r, float span, float dpi) {
    const float chord = 2.0f * mid_r * std::sin(std::min(span, kwheel::kPi) * 0.5f) * 0.88f;
    return std::clamp(chord, 80.0f * dpi, 200.0f * dpi);
}

void draw_wheel(Wheel& w, float width, float height, float dpi, int highlight) {
    ImDrawList* dl = ImGui::GetWindowDrawList();
    const ImGuiStyle& st = ImGui::GetStyle();
    const float size = ImGui::GetFontSize();
    const float small = size * 0.85f;
    const ImVec2 c(width * 0.5f, height * 0.5f);
    const kwheel::RingSet& rs = w.model.radii();
    const kwheel::Tree& tree = w.model.tree();
    const ImU32 base = tint(st.Colors[ImGuiCol_PopupBg], 0.88f);
    const ImU32 lit = tint(st.Colors[ImGuiCol_HeaderHovered], 1.0f);
    const ImU32 opened = tint(st.Colors[ImGuiCol_Header], 0.95f);  // the entry whose sub-entries the next ring shows
    const ImU32 line = tint(st.Colors[ImGuiCol_Border], 1.0f);
    const ImU32 text = ImGui::ColorConvertFloat4ToU32(st.Colors[ImGuiCol_Text]);
    const ImU32 dim = ImGui::ColorConvertFloat4ToU32(st.Colors[ImGuiCol_TextDisabled]);

    dl->AddRectFilled(ImVec2(0, 0), ImVec2(width, height), IM_COL32(0, 0, 0, 70));  // dims the screen a little
    const int open_rings = w.model.open_rings();
    for (int level = 0; level < open_rings; ++level) {
        const float r0 = level == 0 ? rs.r[0] : rs.r[level] + 2.0f * dpi, r1 = rs.r[level + 1];
        const int n = w.model.page_items(level);
        const float span = w.model.span(level);
        const float mid_r = (r0 + r1) * 0.5f + (r1 - r0) * 0.08f;
        const float gap = std::max(3.0f * dpi / r1, 0.012f);  // a thin gap between the sectors
        const int open_node = w.model.open_node(level);
        for (int s = 0; s < n; ++s) {
            const float a = w.model.sector_center(level, s);
            const int node = w.model.entry_of(level, s);
            const bool hot = node == highlight;
            ring_segment(dl, c, r0, r1, a - span * 0.5f + gap * 0.5f, a + span * 0.5f - gap * 0.5f,
                         hot ? lit : node == open_node ? opened : base, line, hot ? 2.0f * dpi : 1.0f * dpi);
            if (tree.has_kids(node)) {  // a small arrow at the outer edge: it has sub-entries
                float tx, ty, lx, ly, rx, ry;
                const float tip = r1 - 4.0f * dpi, back = r1 - 11.0f * dpi, half = 5.0f * dpi / back;
                kwheel::polar(a, tip, &tx, &ty);
                kwheel::polar(a - half, back, &lx, &ly);
                kwheel::polar(a + half, back, &rx, &ry);
                dl->AddTriangleFilled(ImVec2(c.x + tx, c.y + ty), ImVec2(c.x + lx, c.y + ly), ImVec2(c.x + rx, c.y + ry),
                                      hot || node == open_node ? IM_COL32(255, 255, 255, 235) : dim);
            }
        }
        // the labels: name, and the details on a second line
        for (int s = 0; s < n; ++s) {
            const float a = w.model.sector_center(level, s);
            const float max_w = rs.count > 1 ? std::min(kwheel::label_room(a, span, r0, r1, mid_r), 200.0f * dpi)
                                             : label_width(mid_r, span, dpi);
            const int node = w.model.entry_of(level, s);
            float ox, oy;
            kwheel::polar(a, mid_r, &ox, &oy);
            std::string_view name, details;
            kwheel::split_label(w.items[static_cast<size_t>(node)], &name, &details);
            auto fit = [&](std::string_view t, float px) {
                return kwheel::ellipsize(t, max_w, [&](std::string_view v) { return measure(v.data(), v.data() + v.size(), px); });
            };
            const std::string n1 = w.groups.empty() ? fit(name, size)
                : kwheel::fit_with_group(w.groups[static_cast<size_t>(node)].nearest, name, max_w,
                                         [&](std::string_view v) { return measure(v.data(), v.data() + v.size(), size); });
            const std::string n2 = details.empty() ? std::string() : fit(details, small);
            const float h = size + (n2.empty() ? 0.0f : small + 2.0f * dpi);
            float y = c.y + oy - h * 0.5f;
            const bool hot = node == highlight;
            y += text_centered(dl, c.x + ox, y, hot ? IM_COL32(255, 255, 255, 255) : text, size, n1);
            if (!n2.empty()) text_centered(dl, c.x + ox, y + 2.0f * dpi, hot ? IM_COL32(235, 235, 235, 255) : dim, small, n2);
        }
    }
    // the middle: the title, the first ring's page
    dl->AddCircleFilled(c, rs.r[0] - 3.0f * dpi, tint(st.Colors[ImGuiCol_PopupBg], 0.78f), 48);
    dl->AddCircle(c, rs.r[0] - 3.0f * dpi, line, 48, 1.0f * dpi);
    const int pages = w.model.pages(0);
    const float block = (w.title.empty() ? 0.0f : size) + (pages > 1 ? small + 2.0f * dpi : 0.0f);
    float y = c.y - block * 0.5f;
    if (!w.title.empty()) {
        const std::string t = kwheel::ellipsize(w.title, rs.r[0] * 1.7f, [&](std::string_view v) { return measure(v.data(), v.data() + v.size(), size); });
        y += text_centered(dl, c.x, y, text, size, t);
    }
    if (pages > 1) text_centered(dl, c.x, y + 2.0f * dpi, dim, small, std::to_string(w.model.page(0) + 1) + " / " + std::to_string(pages));
    // under the outermost open ring: the highlighted entry in full, and what the keys do
    std::string_view name, details;
    if (highlight >= 0) kwheel::split_label(w.items[static_cast<size_t>(highlight)], &name, &details);
    const char* back = open_rings > 1 ? "back" : "cancel";
    std::string hint;
    if (w.model.hold_mode()) {
        char key[32];
        key_name(w.hold_key, key, sizeof key);
        hint = std::string("Release ") + key + " to choose (in the middle: cancel). Right click or Esc: " + back;
    } else {
        hint = std::string("Click to choose. Right click or Esc: ") + back;
    }
    const int turns = w.model.pointer_ring() < 0 ? open_rings - 1 : w.model.pointer_ring();  // the ring the mouse wheel turns
    if (w.model.pages(turns) > 1) {
        hint += ". Mouse wheel: page";
        if (turns > 0) hint += " (" + std::to_string(w.model.page(turns) + 1) + " / " + std::to_string(w.model.pages(turns)) + ")";
    }
    float by = c.y + rs.r[open_rings] + 12.0f * dpi;
    std::string full_name(name), full_details(details);
    if (highlight >= 0 && !w.groups.empty()) full_name = kwheel::with_group(w.groups[static_cast<size_t>(highlight)].all, name);
    std::vector<std::string> hints{hint};
    if (rs.count > 1 || !w.groups.empty()) {
        // Three rings on a low screen leave little under them, and three labels in a row are long: the text is kept on the
        // screen, moved up when it has to be, then on a dark plate over the ring. (A wheel without sub-entries has its
        // text where it always was.)
        const float room = width - 24.0f * dpi;
        auto wide = [&](float px) { return [px](std::string_view v) { return measure(v.data(), v.data() + v.size(), px); }; };
        full_name = kwheel::ellipsize(full_name, room, wide(size));
        full_details = kwheel::ellipsize(details, room, wide(small));
        hints = kwheel::sentence_lines(hint, room, wide(small));
        // room for a name and its details always, so that the text does not jump as the pointer moves
        const float lines = size + small + 2.0f * dpi + 6.0f * dpi + static_cast<float>(hints.size()) * (small + 2.0f * dpi);
        const float lowest = height - lines - 4.0f * dpi;
        if (by > lowest) {
            by = lowest;
            float half = std::max(wide(size)(full_name), wide(small)(full_details));
            for (const std::string& l : hints) half = std::max(half, wide(small)(l));
            half = half * 0.5f + 8.0f * dpi;
            const float top = highlight >= 0 ? by - 2.0f * dpi : by + 4.0f * dpi;
            const float bottom = highlight >= 0 ? by + lines : by + lines - size - small - 2.0f * dpi;
            dl->AddRectFilled(ImVec2(c.x - half, top), ImVec2(c.x + half, bottom), tint(st.Colors[ImGuiCol_PopupBg], 0.9f), 4.0f * dpi);
        }
    }
    if (highlight >= 0) {
        by += text_centered(dl, c.x, by, IM_COL32(255, 255, 255, 255), size, full_name);
        if (!details.empty()) by += text_centered(dl, c.x, by + 2.0f * dpi, dim, small, full_details) + 2.0f * dpi;
    }
    by += 6.0f * dpi;
    for (const std::string& l : hints) by += text_centered(dl, c.x, by, dim, small, l) + 2.0f * dpi;
}

// Ends `w` with `choice` and calls its fn, unless wheel_close took it out first (then fn must not run: exactly once).
// This wheel's gate is taken before the wheel moves from g_wheel to g_running under g_mu, so wheel_close(w->handle)
// either removes g_wheel without waiting or finds w in g_running and waits only on w->gate. Only the fn call runs under
// the gate (it is SEH-guarded), never the ImGui drawing: a fault there cannot leave the gate locked.
void finish(const std::shared_ptr<Wheel>& w, int choice) {
    std::lock_guard<std::recursive_mutex> gate(w->gate);
    {
        std::lock_guard<std::mutex> lk(g_mu);
        if (g_wheel != w) return;  // closed (wheel_close) in the meantime: no callback
        g_running.push_back(w);
        g_wheel.reset();
        g_wheel_active.store(false, std::memory_order_relaxed);
    }
    struct RunningGuard {
        const std::shared_ptr<Wheel>& wheel;
        ~RunningGuard() {
            std::lock_guard<std::mutex> lk(g_mu);
            auto it = std::find(g_running.begin(), g_running.end(), wheel);
            if (it != g_running.end()) g_running.erase(it);
        }
    } running{w};
    if (choice >= 0 && !w->entry_of.empty()) choice = w->entry_of[static_cast<size_t>(choice)];  // shown flat
    logf(KILN_LOG_DEBUG, "ui: wheel %s", choice >= 0 ? ("picked entry " + std::to_string(choice)).c_str() : "cancelled");
    if (!guarded_wheel_fn(w->fn, choice, w->user)) set_error("a wheel callback faulted");
}

}  // namespace

void wheel_frame(float width, float height, float dpi) {
    std::shared_ptr<Wheel> w;
    {
        std::lock_guard<std::mutex> lk(g_mu);
        w = g_wheel;
    }
    if (!w || !w->ready.load(std::memory_order_acquire)) return;
    ImGuiIO& io = ImGui::GetIO();
    w->model.set_radii(kwheel::ring_set(width, height, dpi, w->rings));

    // a full-screen window with no background on top of the others: it takes the pointer from everything below
    ImGui::SetNextWindowPos(ImVec2(0, 0), ImGuiCond_Always);
    ImGui::SetNextWindowSize(ImVec2(width, height), ImGuiCond_Always);
    ImGui::SetNextWindowFocus();
    ImGui::PushStyleVar(ImGuiStyleVar_WindowPadding, ImVec2(0, 0));
    ImGui::PushStyleVar(ImGuiStyleVar_WindowBorderSize, 0.0f);
    constexpr ImGuiWindowFlags kFlags = ImGuiWindowFlags_NoDecoration | ImGuiWindowFlags_NoBackground | ImGuiWindowFlags_NoMove |
                                        ImGuiWindowFlags_NoSavedSettings | ImGuiWindowFlags_NoNav | ImGuiWindowFlags_NoScrollWithMouse;
    const bool visible = ImGui::Begin("##kiln.wheel", nullptr, kFlags);

    kwheel::Inputs in;
    const bool pointer = ImGui::IsMousePosValid(&io.MousePos);
    if (pointer) {
        in.dx = io.MousePos.x - width * 0.5f;
        in.dy = io.MousePos.y - height * 0.5f;
    } else {
        in.dx = in.dy = NAN;  // no highlight
    }
    const bool first_frame = w->frames == 0;
    in.left_click = !first_frame && ImGui::IsMouseClicked(ImGuiMouseButton_Left, false);  // not the click that opened it
    in.right_click = !first_frame && ImGui::IsMouseClicked(ImGuiMouseButton_Right, false);
    in.escape = w->escape.exchange(false);
    in.turn = io.MouseWheel < 0 ? 1 : io.MouseWheel > 0 ? -1 : 0;
    if (w->pressed.exchange(false)) {
        in.hold_pressed = true;
        in.hold_repeat = w->press_repeat.load();
        in.press_ms = w->press_ms.load();
    }
    if (w->released.exchange(false)) {
        in.hold_released = true;
        in.release_ms = w->release_ms.load();
    }
    const kwheel::Step step = w->model.step(in);
    if (visible) draw_wheel(*w, width, height, dpi, step.highlight);
    ++w->frames;
    ImGui::End();
    ImGui::PopStyleVar(2);
    if (step.kind == kwheel::Step::Pick) finish(w, step.choice);
    else if (step.kind == kwheel::Step::Cancel) finish(w, -1);
}

void wheel_cancel_undrawable() {
    std::shared_ptr<Wheel> w;
    {
        std::lock_guard<std::mutex> lk(g_mu);
        w = g_wheel;
    }
    if (!w) return;
    logf(KILN_LOG_WARN, "ui: the overlay is off: the open wheel is cancelled (the game gets its input back)");
    finish(w, -1);
}

bool wheel_on_key(const KilnUiKey& k) {
    std::shared_ptr<Wheel> w;
    {
        std::lock_guard<std::mutex> lk(g_mu);
        w = g_wheel;
    }
    if (!w) return false;
    if (k.down) {
        if (k.vk == VK_ESCAPE && !k.repeat) {
            w->escape.store(true);
            return true;
        }
        // The hold key's down after the wheel opened (the model's HoldStart decides whether it turns hold mode on). The
        // first down since the last frame is the one that counts: a repeat after a new press says nothing more.
        if (w->hold_key && k.vk == w->hold_key && !w->pressed.load()) {
            w->press_ms.store(now_ms());
            w->press_repeat.store(k.repeat);
            w->pressed.store(true);
        }
        return false;  // the game gets the key too, as before
    }
    if (w->hold_key && k.vk == w->hold_key) {
        w->release_ms.store(now_ms());
        w->released.store(true);
    }
    return false;  // releases always reach the game
}

namespace {

std::string copied(KilnStr s, size_t max_bytes) {
    return kwheel::clean_text(std::string_view(s.ptr ? s.ptr : "", s.ptr ? s.len : 0), max_bytes);
}

// Opens `w` (its items and title are filled in) with `tree`: what wheel_open and wheel_open_tree share.
KilnResult open_wheel(const std::shared_ptr<Wheel>& w, kwheel::Tree tree, KilnOwner owner, uint32_t hold_key, KilnUiWheelFn fn,
                      void* user, KilnHandle* out) {
    try {
        w->handle = next_handle();
    } catch (const std::bad_alloc&) {
        return KILN_ERR_INTERNAL;  // allocation failure must not unwind through the C ABI
    }
    w->owner = owner;
    w->hold_key = hold_key;
    w->fn = fn;
    w->user = user;
    w->opened_ms = now_ms();
    if (menu_open_in_overlay() || g_page_capture.load()) return KILN_ERR_UNAVAILABLE;  // the Kiln menu has the input
    KilnUiStatus status{};
    vk_status(&status);
    if (!input_attached() || !status.swapchain) return KILN_ERR_UNAVAILABLE;  // nothing could draw it
    const uint32_t count = static_cast<uint32_t>(tree.count());
    w->rings = tree.rings;
    try {
        w->model = kwheel::TreeModel(std::move(tree), false, w->opened_ms,
                                     kwheel::ring_set(static_cast<float>(status.width), static_cast<float>(status.height), status.dpi_scale, w->rings));
    } catch (const std::bad_alloc&) {
        return KILN_ERR_INTERNAL;
    }
    {
        std::lock_guard<std::mutex> lk(g_mu);
        if (owner_gone(owner)) return KILN_ERR_REVOKED;  // bugs-1206 (owner_retire.cpp)
        if (g_wheel) return KILN_ERR_UNAVAILABLE;  // one wheel at a time
        g_wheel = w;
        g_wheel_active.store(true, std::memory_order_relaxed);
    }
    // The hold key counts when it is down as the wheel opens, or when its down arrives just after (wheel_math.h's
    // HoldStart: the caller can know of the key before this thread's messages do). It is checked after the wheel can see
    // key events: a release in between is either seen here (the key is up) or delivered to the wheel (and acted on once
    // it is ready).
    if (w->hold_key && input_key_held(w->hold_key)) w->model.set_hold(true);
    w->ready.store(true, std::memory_order_release);
    logf(KILN_LOG_DEBUG, "ui: wheel opened (%u entries%s%s)", count, w->rings > 1 ? ", sub-entries" : "",
         w->model.hold_mode() ? ", hold key down" : "");
    if (out) *out = w->handle;
    return KILN_OK;
}

}  // namespace

KilnResult wheel_open(KilnOwner owner, const KilnUiWheel* def, KilnUiWheelFn fn, void* user, KilnHandle* out) {
    if (!overlay_draws()) return KILN_ERR_UNAVAILABLE;  // off from the start, or turned off since (it could never be drawn)
    if (!def || !fn || def->size < sizeof(KilnUiWheel) || def->flags != 0) return KILN_ERR_INVALID_ARGUMENT;
    if (def->count < 1 || def->count > static_cast<uint32_t>(INT32_MAX) || !def->items) return KILN_ERR_INVALID_ARGUMENT;
    if (!kwheel::valid_hold_key(def->hold_key)) return KILN_ERR_INVALID_ARGUMENT;
    if ((def->title.len && !def->title.ptr)) return KILN_ERR_INVALID_ARGUMENT;
    std::shared_ptr<Wheel> w;
    kwheel::Tree tree;
    try {
        w = std::make_shared<Wheel>();
        for (uint32_t i = 0; i < def->count; ++i) {
            const KilnStr s = def->items[i];
            if (s.len && !s.ptr) return KILN_ERR_INVALID_ARGUMENT;
            w->items.push_back(copied(s, kwheel::kMaxLabelBytes));
        }
        w->title = copied(def->title, kwheel::kMaxTitleBytes);
        tree = kwheel::flat_tree(static_cast<int>(def->count));
    } catch (const std::bad_alloc&) {
        return KILN_ERR_INTERNAL;  // allocation failure must not unwind through the C ABI
    }
    return open_wheel(w, std::move(tree), owner, def->hold_key, fn, user, out);
}

KilnResult wheel_open_tree(KilnOwner owner, const KilnUiWheelTree* def, KilnUiWheelFn fn, void* user, KilnHandle* out) {
    if (!overlay_draws()) return KILN_ERR_UNAVAILABLE;
    if (!def || !fn || def->size < sizeof(KilnUiWheelTree) || def->flags != 0) return KILN_ERR_INVALID_ARGUMENT;
    if (def->count < 1 || def->count > static_cast<uint32_t>(INT32_MAX) || !def->items) return KILN_ERR_INVALID_ARGUMENT;
    if (def->item_size < sizeof(KilnUiWheelItem) || def->item_size % alignof(KilnUiWheelItem) != 0 || def->reserved != 0)
        return KILN_ERR_INVALID_ARGUMENT;
    if (!kwheel::valid_hold_key(def->hold_key)) return KILN_ERR_INVALID_ARGUMENT;
    if ((def->title.len && !def->title.ptr)) return KILN_ERR_INVALID_ARGUMENT;
    std::shared_ptr<Wheel> w;
    kwheel::Tree tree;
    try {
        w = std::make_shared<Wheel>();
        std::vector<int32_t> parents;
        const KilnUiWheelItem* item = def->items;
        uint32_t cut_labels = 0;
        size_t max_label_len = 0;
        for (uint32_t i = 0; i < def->count; ++i) {
            const KilnUiWheelItem it = *item;
            // item_size on, not sizeof: the entries of a caller with a later header are larger
            item = reinterpret_cast<const KilnUiWheelItem*>(reinterpret_cast<const char*>(item) + def->item_size);
            if ((it.label.len && !it.label.ptr) || it.flags != 0) return KILN_ERR_INVALID_ARGUMENT;
            if (it.label.len > kwheel::kMaxLabelBytes) {
                ++cut_labels;
                if (it.label.len > max_label_len) max_label_len = it.label.len;
            }
            w->items.push_back(copied(it.label, kwheel::kMaxLabelBytes));
            parents.push_back(it.parent);
        }
        const bool title_cut = def->title.len > kwheel::kMaxTitleBytes;
        w->title = copied(def->title, kwheel::kMaxTitleBytes);
        int bad = -1;
        const kwheel::TreeError e = kwheel::build_tree(parents.data(), static_cast<int>(def->count), &tree, &bad);
        if (e != kwheel::TreeError::None) {
            logf(KILN_LOG_WARN, "ui: wheel_open_tree refused: entry %d %s", bad,
                 e == kwheel::TreeError::TooDeep ? "would be in a fourth ring (a wheel has at most 3)"
                                                 : "names a parent that is not -1 or an earlier entry");
            return KILN_ERR_INVALID_ARGUMENT;
        }
        if (title_cut || cut_labels) {
            bool warn_title = false, warn_label = false;
            {
                std::lock_guard<std::mutex> lk(g_mu);
                if (title_cut) warn_title = g_tree_title_warned.insert(owner).second;
                if (cut_labels) warn_label = g_tree_label_warned.insert(owner).second;
            }
            if (warn_title) {
                warn_for(owner, "ui: wheel_open_tree title length %zu bytes exceeds %zu bytes and was cut",
                         def->title.len, kwheel::kMaxTitleBytes);
            }
            if (warn_label) {
                warn_for(owner, "ui: wheel_open_tree cut %u label(s) longer than %zu bytes (longest %zu bytes)",
                         cut_labels, kwheel::kMaxLabelBytes, max_label_len);
            }
        }
        if (tree.rings > 1 && !wheel_rings_shown()) {
            // the player's switch: the same entries to pick, as one ring (a slice reads "Wolf: Dismiss", the text under
            // the wheel "Beasts: Wolf: Dismiss")
            w->entry_of = kwheel::leaves_in_order(tree);
            std::vector<std::string> flat;
            for (const int32_t leaf : w->entry_of) {
                w->groups.push_back(kwheel::flat_group(tree, w->items, leaf));
                flat.push_back(w->items[static_cast<size_t>(leaf)]);
            }
            w->items = std::move(flat);
            tree = kwheel::flat_tree(static_cast<int>(w->entry_of.size()));
        }
    } catch (const std::bad_alloc&) {
        return KILN_ERR_INTERNAL;
    }
    return open_wheel(w, std::move(tree), owner, def->hold_key, fn, user, out);
}

// kiln.json "ui": {"wheelRings": false}: the launcher's switch works without a restart, within half a second. A mod may
// ask every frame, so the file is read again only when it changed (chat_setting.h LiveSetting).
bool wheel_rings_shown() {
    static LiveSetting setting("wheelRings", true);
    return chat_kiln_json_live(setting);
}

void wheel_owner_retired(KilnOwner owner) {
    // not waited for (an owner-retiring observer never waits): finish() finds the wheel gone and calls nothing
    std::lock_guard<std::mutex> lk(g_mu);
    if (!owner) return;
    g_tree_title_warned.erase(owner);
    g_tree_label_warned.erase(owner);
    if (!g_wheel || g_wheel->owner != owner) return;
    g_wheel.reset();
    g_wheel_active.store(false, std::memory_order_relaxed);
}

KilnResult wheel_close(KilnHandle handle) {
    std::shared_ptr<Wheel> running;
    {
        std::lock_guard<std::mutex> lk(g_mu);
        if (g_wheel && g_wheel->handle == handle) {
            g_wheel.reset();
            g_wheel_active.store(false, std::memory_order_relaxed);
            return KILN_OK;  // taken out before finish() could run its callback: nothing to wait for
        }
        for (const auto& w : g_running) {
            if (w->handle == handle) {
                running = w;
                break;
            }
        }
    }
    // Wait only if this wheel's own callback is running on the render thread (a call from the callback itself passes: its gate is recursive).
    if (running) std::lock_guard<std::recursive_mutex> gate(running->gate);
    return KILN_ERR_NOT_FOUND;
}

}  // namespace kui
