// SPDX-License-Identifier: MIT
// gate: binder localRender (kiln.ui's own drawing and the game client's window, UI, render and upscaler memory it
// hooks or reads: the client-owned kind localRender, schema/registry/localRender.json (outlines, the overlay, Kiln's
// menu lines; nothing of it reaches another player); DESIGN 8.1 G15)
// kiln.ui: the game's popup panels over its UI (feature ui.popups, GitHub issue 117; docs/re/game-ui.md "Popup panels
// over the inventory", sigdb/symbols/client.d/ui-popups.json). Static analysis of client 26430625; nothing here has
// been seen running yet.
//
// The game builds each popup panel (the item menu an RMB on an inventory slot opens: Equip, Salvage, Delete; drop-downs;
// the map's and the settings' context menus) through one builder, PopupWindowBegin(frame, closed*, params*, name*),
// which opens a window at the params' layer and the panel inside it as a child frame at frame + popup.subframe; that
// child's layout node is at frame + popup.panel (= subframe + 8). A raw link calls the builder and then reads the node's
// laid-out rectangle (node + node.rect, the offset UiNodeRect returns): the previous UI frame's layout, in UI units,
// the space of the slots' rectangles Ui.Inventory marks. Nothing is written into the game and no game function is called.
// After each UI frame the panels seen in it (and the game's error popup byte, feature ui.error_popup) are published;
// kiln.ui's popups() hands them to Kiln.Ui, which leaves out the marks under them.
//
// Fail safe: without the feature (a pattern or constant that does not resolve, a refused hook) nothing is published and
// marks are drawn as before. A panel whose rectangle is not readable or not plausible (its first frame: the node has no
// layout yet), and more than KILN_UI_POPUPS_MAX panels, set KILN_UI_POPUP_UNKNOWN: Kiln.Ui then hides every mark while
// it lasts. Threads: the builder and the after-frame on the game's UI thread (a builder call outside a UI frame is not
// counted); popups() on any (lock-free seqlock copy). popups_install runs while the UI frame link is already in (game_install
// hooks GameUiFrame first), so the layout is filled in before g_on says so (release / acquire): a UI frame never reads a
// half-written layout.
//
// The game's floating item tooltip (feature ui.item_viewer_popup, GitHub issue 360; docs/re/game-ui.md "The item tooltip
// over the inventory"): a chest-style transfer window and the Character equipment screen draw the details of the hovered
// or focused slot's item in a panel beside it, through ItemViewerWindow, not PopupWindowBegin. ItemViewerWindow places the
// panel with UiNodeSetOffset(node, {x, y}) (mov [node+0x70], rdx), x and y in UI units next to the slot's own rect; a
// checked read-only tap on that call (ui/ItemViewerPlace) takes this frame's position from rdx and the panel's size from
// its node's rect (the previous layout, as for the panels), and the after-frame publishes it with KILN_UI_POPUP_TOOLTIP
// (not KILN_UI_POPUP_PANEL: GameScreen.PopupOpen keeps meaning menus and drop-downs). On the tooltip's first frame its
// node has no size yet: the flag without a rectangle (marks as before for that frame; UNKNOWN would blink every mark off
// each time a tooltip appears). The tap sits after ItemViewerWindow's no-item return: without a tooltip it never runs.
// Read only with ui.popups (the same frame, node layout and snapshot); without the feature or its tap the panels are read
// as before and marks are drawn over the tooltip as before. The capability row says so: where the feature resolved but
// the tooltip is not read (its tap not resolved by kiln.gate.functions, refused at start, or switched off after a fault),
// kiln.ui reports ui.item_viewer_popup faulted in kiln.caps, and takes that back when a later start reads it.
#include <windows.h>

#include <atomic>
#include <cmath>
#include <cstdint>
#include <cstdio>
#include <cstring>

#include "game_functions/ui.g.h"
#include "seq_snap.h"
#include "services/kiln_caps.h"
#include "ui.h"

namespace kui {
namespace {

struct PopupLayout {
    int64_t subframe = 0, panel = 0, rect = 0;  // frame + subframe (the panel's frame), frame + panel -> node, node + rect
    int64_t popups = 0, error = 0;              // sys10 + popups + error: u8, the error popup (feature ui.error_popup)
    bool error_on = false;
} P;  // written by popups_install only while g_on is false; read on the UI thread after g_on's acquire
std::atomic<bool> g_on{false};

struct PopupsSubs {
    kiln::gate::functions::Subscription begin;
    kiln::gate::functions::Subscription place;  // the item tooltip's (feature ui.item_viewer_popup)
};
PopupsSubs& popups_subs() {
    static auto* s = new PopupsSubs;  // never destroyed: static dtors must not call into kiln-core at process exit
    return *s;
}
const KilnGateFunctionsApi* popups_gf_api() noexcept {
    if (const auto* t = kiln::gate::functions::bound()) return t;
    if (g_api && g_api->size >= offsetof(KilnApi, service) + sizeof(g_api->service) && g_api->service) {
        return kiln::gate::functions::bind_from(g_api);
    }
    return nullptr;
}

// the UI frame being built (UI thread only)
struct Collect {
    bool active = false;
    uint32_t flags = 0, count = 0;
    KilnUiPopupRect rect[KILN_UI_POPUPS_MAX] = {};
};
thread_local Collect t_collect;

// Single-writer lock-free snapshot: popups_install / popups_after_frame (UI thread) publish; popups_state reads lock-free.
SeqSnap<KilnUiPopups> g_state_snap;

template <typename T>
bool rd(uintptr_t a, T& out) {
    if (a < 0x10000) return false;
    __try {
        out = *reinterpret_cast<const T*>(a);
        return true;
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        return false;
    }
}

}  // namespace

bool popup_rect_plausible(const KilnUiPopupRect& r) {
    auto in = [](float v, float lo, float hi) { return std::isfinite(v) && v >= lo && v <= hi; };
    return in(r.x, -100000.0f, 100000.0f) && in(r.y, -100000.0f, 100000.0f) && in(r.width, 0.0f, 100000.0f) &&
           in(r.height, 0.0f, 100000.0f) && r.width > 0.0f && r.height > 0.0f;
}

namespace {

void note_panel(uintptr_t frame) {
    Collect& c = t_collect;
    c.flags |= KILN_UI_POPUP_PANEL;
    if (c.count >= KILN_UI_POPUPS_MAX) {
        c.flags |= KILN_UI_POPUP_UNKNOWN;
        return;
    }
    uintptr_t node = 0;
    KilnUiPopupRect r{};
    if (!frame || !rd(frame + static_cast<uintptr_t>(P.panel), node) || !rd(node + static_cast<uintptr_t>(P.rect), r) ||
        !popup_rect_plausible(r)) {
        c.flags |= KILN_UI_POPUP_UNKNOWN;
        return;
    }
    c.rect[c.count++] = r;
}

// The item tooltip's panel, placed at position ({x, y} floats) this frame; its size is its node's previous layout.
void note_tooltip(uintptr_t node, uint64_t position) {
    Collect& c = t_collect;
    c.flags |= KILN_UI_POPUP_TOOLTIP;
    KilnUiPopupRect laid{}, r{};
    std::memcpy(&r.x, &position, sizeof r.x);
    std::memcpy(&r.y, reinterpret_cast<const char*>(&position) + sizeof r.x, sizeof r.y);
    if (!node || !rd(node + static_cast<uintptr_t>(P.rect), laid)) return;
    r.width = laid.width;
    r.height = laid.height;
    if (!popup_rect_plausible(r)) return;  // its first frame (no size yet): marks as before for it
    if (c.count >= KILN_UI_POPUPS_MAX) {
        c.flags |= KILN_UI_POPUP_UNKNOWN;
        return;
    }
    c.rect[c.count++] = r;
}

bool cst(const char* n, int64_t* out) { return g_api->constant(KilnStr{n, std::strlen(n)}, out) == KILN_OK; }
bool feat(const char* n) { return g_api->feature(KilnStr{n, std::strlen(n)}); }

// ui.item_viewer_popup's row (kiln.caps): the core reports the sigdb feature; kiln.ui adds "faulted" while the feature
// resolved but the tooltip is not read, and takes its report back (available) when a later start reads it. Any thread
// (a fault's on_disabled runs on the UI thread). Without kiln.caps: kiln.log only.
constexpr char kViewerRow[] = "ui.item_viewer_popup";
std::atomic<bool> g_viewer_faulted{false};  // kiln.ui's report on the row says faulted

void viewer_row(bool faulted, const char* why) {
    if (!faulted && !g_viewer_faulted.load(std::memory_order_acquire)) return;  // nothing of kiln.ui's to take back
    g_viewer_faulted.store(faulted, std::memory_order_release);
    if (!g_api || g_api->size < offsetof(KilnApi, service) + sizeof(g_api->service) || !g_api->service) return;
    const auto* caps =
        static_cast<const KilnCapsApi*>(g_api->service(KilnStr{KILN_CAPS_SERVICE, sizeof(KILN_CAPS_SERVICE) - 1}, 1));
    if (!caps || caps->header.size < offsetof(KilnCapsApi, report) + sizeof(caps->report) || !caps->report) return;
    caps->report(g_owner, KilnStr{kViewerRow, sizeof kViewerRow - 1}, faulted ? KILN_CAP_UNAVAILABLE : KILN_CAP_AVAILABLE,
                 faulted ? KILN_CAP_REASON_FAULTED : KILN_CAP_REASON_NONE, KilnStr{why, faulted ? std::strlen(why) : 0});
}

}  // namespace

bool popups_install() {
    g_on.store(false, std::memory_order_release);
    popups_subs().place.reset();
    popups_subs().begin.reset();
    g_state_snap.write(KilnUiPopups{});
    viewer_row(false, "");  // this start decides: a fault an earlier one reported is taken back (before any subscribe)
    namespace gf = kiln::gate::functions;
    const KilnGateFunctionsApi* gf_api = popups_gf_api();
    PopupLayout l{};
    bool on = feat("ui.popups") && gf::ui::popupWindowBegin::is_resolved(gf_api) &&
              cst("ui/popup.subframe", &l.subframe) && cst("ui/popup.panel", &l.panel) && cst("ui/node.rect", &l.rect);
    // what the reads rely on: the panel's node is the child frame's second word, small offsets inside the frame and node
    if (on && (l.subframe <= 0 || l.subframe > 0x1000 || l.panel != l.subframe + 8 || l.rect <= 0 || l.rect > 0x1000)) {
        logf(KILN_LOG_WARN, "ui: ui.popups constants look wrong on this build: Ui.Inventory marks ignore the game's popups");
        on = false;
    }
    if (!on) {
        logf(KILN_LOG_INFO, "ui: the game's popup panels are not read on this build (feature ui.popups off): "
                            "Ui.Inventory marks ignore them");
        return false;
    }
    l.error_on = feat("ui.error_popup") && cst("ui/sys.popups", &l.popups) && cst("ui/popups.error", &l.error);
    P = l;  // g_on is false: no UI frame reads it (the callback counts nothing before popups_frame_begin saw g_on)
    auto sub = gf::ui::popupWindowBegin::after(
        gf_api, g_owner,
        [](const gf::ui::popupWindowBegin::AfterEvent& ev) {
            if (ev.cancelled() || !t_collect.active) return;
            const uintptr_t r = reinterpret_cast<uintptr_t>(ev.result());
            const uintptr_t frame = reinterpret_cast<uintptr_t>(ev.frame);
            note_panel(r ? r : frame);  // the builder returns its frame
        },
        /*priority=*/0, /*flags=*/0, "ui/PopupWindowBegin");
    if (!sub) {
        logf(KILN_LOG_WARN, "ui: hooking the game's popup-panel builder failed (%d): Ui.Inventory marks ignore the game's popups",
             static_cast<int>(sub.status()));
        return false;
    }
    popups_subs().begin = std::move(sub);
    // the item tooltip (GitHub issue 360): optional, the panels are read without it. Off by sigdb: the core's row says
    // why. Resolved but not read: kiln.ui's report says faulted (viewer_row).
    const char* tooltip = "off on this build";
    if (feat("ui.item_viewer_popup")) {
        char refused[192];
        const char* why = nullptr;
        if (!gf::ui::itemViewerWindow::tap_place::is_resolved(gf_api)) {
            tooltip = "not resolved";
            why = "kiln.gate.functions has no resolved tap ui.itemViewerWindow#place on this build: Ui.Inventory marks "
                  "are drawn over the game's item tooltip";
        } else {
            auto place = gf::ui::itemViewerWindow::tap_place::observe(
                gf_api, g_owner,
                [](const gf::ui::itemViewerWindow::tap_place::Event& ev) {
                    if (!t_collect.active) return;
                    note_tooltip(reinterpret_cast<uintptr_t>(ev.node), ev.position);
                },
                /*priority=*/0, /*flags=*/0, "ui/ItemViewerPlace",
                [](KilnHandle) {  // switched off after a fault (UI thread, outside Kiln's locks): for good
                    static const char off[] = "kiln.ui's tap on the game's item tooltip faulted and was switched off "
                                              "(see kiln.log): Ui.Inventory marks are drawn over the tooltip";
                    logf(KILN_LOG_WARN, "ui: %s", off);
                    viewer_row(true, off);
                });
            if (place) {
                tooltip = "on";
                popups_subs().place = std::move(place);
            } else {
                tooltip = "refused";
                std::snprintf(refused, sizeof refused,
                              "kiln.ui could not install its tap on the game's item tooltip (%d): Ui.Inventory marks are "
                              "drawn over the tooltip",
                              static_cast<int>(place.status()));
                why = refused;
            }
        }
        if (why) {
            logf(KILN_LOG_WARN, "ui: %s", why);
            viewer_row(true, why);
        }
    }
    {
        KilnUiPopups init{};
        init.available = 1;
        g_state_snap.write(init);
    }
    g_on.store(true, std::memory_order_release);
    logf(KILN_LOG_INFO, "ui: the game's popup panels are read (error popup %s, item tooltip %s): Ui.Inventory marks step aside "
                        "for them", P.error_on ? "on" : "off", tooltip);
    return true;
}

void popups_frame_begin() {
    if (!g_on.load(std::memory_order_acquire)) return;
    t_collect = Collect{};
    t_collect.active = true;
}

void popups_after_frame(uintptr_t sys10, uint64_t frame) {
    if (!g_on.load(std::memory_order_acquire)) return;
    Collect c = t_collect;
    t_collect = Collect{};
    if (!c.active) c = Collect{};  // a frame that did not begin here (not seen): publish no panel rather than a stale one
    uint8_t error = 0;
    if (P.error_on && sys10 && rd(sys10 + static_cast<uintptr_t>(P.popups + P.error), error) && error)
        c.flags |= KILN_UI_POPUP_ERROR;
    KilnUiPopups next{};
    next.available = 1;
    next.flags = c.flags;
    next.count = c.count;
    next.frame = frame;
    if (c.count > 0) std::memcpy(next.rect, c.rect, sizeof(KilnUiPopupRect) * c.count);
    g_state_snap.write(next);
}

KilnResult popups_state(KilnUiPopups* out) {
    if (!out || out->size < sizeof(KilnUiPopups)) return KILN_ERR_INVALID_ARGUMENT;
    *out = g_state_snap.read();
    out->size = sizeof(KilnUiPopups);
    return out->available ? KILN_OK : KILN_ERR_UNAVAILABLE;
}

#ifdef KILN_UI_POPUPS_TESTS
void popups_reset_for_tests() {
    g_on.store(false, std::memory_order_relaxed);
    P = PopupLayout{};
    t_collect = Collect{};
    g_state_snap.write(KilnUiPopups{});
    popups_subs().place.reset();
    popups_subs().begin.reset();
    g_viewer_faulted.store(false, std::memory_order_relaxed);  // a new process: kiln.caps holds no report of kiln.ui's
}
#endif

}  // namespace kui
