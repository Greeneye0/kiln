// SPDX-License-Identifier: MIT
// The game's popup panels (popups.cpp, GitHub issue 117) against stand-ins for the game, under ASan/UBSan: a fake popup-panel
// builder that returns its frame, a frame whose panel node sits at +0x1a8 and a node whose laid-out rectangle sits at
// +0x114 (client 26430625's offsets), a fake UI system block with the error popup byte, and kiln.hooks' test RawHook.
// Checks: the feature or a constant missing, odd constants and a refused hook leave it off (popups() UNAVAILABLE,
// available 0: marks as before); a panel drawn in a frame is published with its rectangle after that frame and gone the
// frame after; an unreadable, empty or not finite rectangle and a fifth panel say UNKNOWN; a builder call outside a UI
// frame is not counted; the error popup; the caller's size.
// The game's floating item tooltip (GitHub issue 360, feature ui.item_viewer_popup): its place tap (rcx the panel's node,
// rdx its {x, y}) fired inside a UI frame publishes {x, y, the node's laid-out width and height} with flag TOOLTIP (not
// PANEL); its first frame (no size yet), an unreadable node or a not finite position publish the flag without a
// rectangle (marks as before, no UNKNOWN); a fire outside a UI frame is not counted; the feature off, ui.popups off or a
// refused tap leave it out while the panels keep working; the tap is installed checked. Capability ui.item_viewer_popup
// says what is true (kiln.caps, a fake registry here): faulted when the feature resolved but the tooltip is not read
// (its tap not resolved, refused at start, switched off after a fault), taken back by a later start that reads it.
#define KILN_UI_POPUPS_TESTS 1
#include <cmath>
#include <cstdarg>
#include <cstdio>
#include <cstring>
#include <limits>
#include <map>
#include <memory>
#include <set>
#include <string>
#include <vector>

#include "../popups.cpp"
#include "gf_lookup_count.h"
#include "services/game_functions_core.h"
#include "services/kiln_caps.h"

namespace kui {
const KilnApi* g_api = nullptr;
KilnOwner g_owner = 7;
static std::vector<std::string> g_log;
void logf(int, const char* fmt, ...) {
    char b[512];
    va_list ap;
    va_start(ap, fmt);
    std::vsnprintf(b, sizeof b, fmt, ap);
    va_end(ap);
    g_log.emplace_back(b);
}
void popups_reset_for_tests();
}  // namespace kui

static int g_fail = 0, g_checks = 0;
#define CHECK(cond)                                                     \
    do {                                                                \
        ++g_checks;                                                     \
        if (!(cond)) {                                                  \
            std::printf("FAIL %s:%d: %s\n", __FILE__, __LINE__, #cond); \
            ++g_fail;                                                   \
        }                                                               \
    } while (0)

// ---- the fake game ----
struct Panel {
    alignas(16) uint8_t frame[0x500];
    alignas(16) uint8_t node[0x200];
};
static Panel g_panels[6];
alignas(16) static uint8_t g_system[0x800];  // the UI system: GameUiFrame gets system + 0x10
static int g_begin_calls = 0;
static void* fake_begin(void* frame, void*, void*, void*) {
    ++g_begin_calls;
    return frame;
}
static void set_rect(Panel& p, float x, float y, float w, float h) {
    const float r[4] = {x, y, w, h};
    std::memcpy(p.node + 0x114, r, sizeof r);
    const uintptr_t node = reinterpret_cast<uintptr_t>(p.node);
    std::memcpy(p.frame + 0x1a8, &node, sizeof node);
}
static uintptr_t sys10() { return reinterpret_cast<uintptr_t>(g_system) + 0x10; }
// the item tooltip's panel node (ui/ItemViewerPlace's rcx): its laid-out rectangle at +0x114, of the previous layout
alignas(16) static uint8_t g_viewer_node[0x200];
alignas(16) static uint8_t g_viewer_code[64];  // where the fake sigdb puts ui/ItemViewerWindow and its place tap
static void set_viewer_size(float w, float h) {
    const float r[4] = {-1, -1, w, h};  // the layout's x, y are last frame's place: Kiln takes this frame's from rdx
    std::memcpy(g_viewer_node + 0x114, r, sizeof r);
}
static uint64_t packed(float x, float y) {
    uint64_t v = 0;
    std::memcpy(&v, &x, 4);
    std::memcpy(reinterpret_cast<char*>(&v) + 4, &y, 4);
    return v;
}
struct Viewer {
    const void* node;
    float x, y;
};
static int g_tap_installs = 0, g_tap_unchecked = 0;
static bool g_fail_taps = false;
static bool g_fault_taps = false;  // the tap's callback "faults": kiln.gate.functions switches the subscription off

// ---- the fake kiln.caps: kiln.ui's own report per row (one per owner and name, a later one replaces it) ----
struct CapReport {
    uint32_t state = 0, reason = 0;
    std::string text;
};
static std::map<std::string, CapReport> g_caps;
static KilnResult KILN_CALL caps_report(KilnOwner, KilnStr name, uint32_t state, uint32_t reason, KilnStr text) {
    if ((state == KILN_CAP_AVAILABLE) != (reason == KILN_CAP_REASON_NONE)) return KILN_ERR_INVALID_ARGUMENT;
    g_caps[std::string(name.ptr, name.len)] = CapReport{state, reason, std::string(text.ptr, text.len)};
    return KILN_OK;
}
static KilnCapsApi make_caps() {
    KilnCapsApi t{};
    t.header.size = sizeof t;
    t.header.version = KILN_CAPS_VERSION;
    t.report = &caps_report;
    return t;
}
static const KilnCapsApi g_caps_table = make_caps();
static bool viewer_faulted() {
    auto it = g_caps.find("ui.item_viewer_popup");
    return it != g_caps.end() && it->second.state == KILN_CAP_UNAVAILABLE && it->second.reason == KILN_CAP_REASON_FAULTED &&
           !it->second.text.empty();
}
static bool viewer_not_faulted() {  // no report of kiln.ui's, or one that took its fault back: the core's sigdb row stands
    auto it = g_caps.find("ui.item_viewer_popup");
    return it == g_caps.end() || (it->second.state == KILN_CAP_AVAILABLE && it->second.reason == KILN_CAP_REASON_NONE);
}

// ---- the fake KilnApi + GameFunctionsCore ----
static std::set<std::string> g_features;
static std::map<std::string, uintptr_t> g_symbols;
static std::map<std::string, int64_t> g_constants;
static bool g_fail_hooks = false;
static std::unique_ptr<kiln::gate::GameFunctionsCore> g_gf_core;
static kiln::gate::functions::ScopedFake g_begin_fake;

static std::string str(KilnStr s) { return std::string(s.ptr, s.len); }
static bool KILN_CALL api_feature(KilnStr n) { return g_features.count(str(n)) > 0; }
static KilnResult KILN_CALL api_symbol(KilnStr n, uintptr_t* out) {
    auto it = g_symbols.find(str(n));
    if (it == g_symbols.end()) return KILN_ERR_NOT_FOUND;
    *out = it->second;
    return KILN_OK;
}
static KilnResult KILN_CALL api_constant(KilnStr n, int64_t* out) {
    auto it = g_constants.find(str(n));
    if (it == g_constants.end()) return KILN_ERR_NOT_FOUND;
    *out = it->second;
    return KILN_OK;
}
static const void* KILN_CALL api_service(KilnStr name, uint32_t) {
    if (str(name) == KILN_GATE_FUNCTIONS_SERVICE) {
        kiln_test::note_gf_lookup();
        if (g_gf_core) return g_gf_core->table();
    }
    if (str(name) == KILN_CAPS_SERVICE) return &g_caps_table;
    return nullptr;
}
static void rebuild_gf() {
    g_begin_fake.reset();
    kiln::gate::functions::bind(nullptr);
    kiln::gate::GameFunctionsEnv env{};
    env.side = KILN_SIDE_CLIENT;
    env.image_base = 0x140000000ull;
    env.image_size = 0x10000000ull;
    env.resolve_symbol = [](void*, std::string_view name, uintptr_t* out) -> bool {
        auto it = g_symbols.find(std::string(name));
        if (it == g_symbols.end() || !it->second) return false;
        *out = it->second;
        return true;
    };
    env.feature_on = [](void*, std::string_view cap) -> bool {
        return g_features.count(std::string(cap)) > 0;
    };
    env.owner_alive = [](void*, KilnOwner) -> bool { return true; };
    env.owner_name = [](void*, KilnOwner) -> std::string { return "kiln.ui"; };
    env.owner_is_advanced_mod = [](void*, KilnOwner) -> bool { return false; };
    env.install_entry_hook = [](void*, uint32_t, uintptr_t, uint32_t, uint32_t, bool, KilnTypedFn, void*,
                                KilnHandle* out) -> KilnResult {
        if (g_fail_hooks) return KILN_ERR_UNAVAILABLE;
        if (out) *out = 1;
        return KILN_OK;
    };
    env.guarded_invoke_sub = [](void*, KilnGameFuncFn fn, KilnGameFuncCall* call, void* user,
                                volatile const bool*) -> bool {
        fn(call, user);
        return true;
    };
    env.guarded_invoke_tap = [](void*, KilnGameTapFn fn, KilnRegisters* regs, uintptr_t caller, void* user) -> bool {
        if (g_fault_taps) return false;  // as the guard reports a structured exception in the callback
        fn(regs, caller, user);
        return true;
    };
    env.install_tap_hook = [](void*, uint32_t, uint32_t, uintptr_t, bool checked, KilnMidFn, void*,
                              KilnHandle* out) -> KilnResult {
        if (g_fail_taps) return KILN_ERR_UNAVAILABLE;
        ++g_tap_installs;
        if (!checked) ++g_tap_unchecked;
        if (out) *out = static_cast<KilnHandle>(900 + g_tap_installs);
        return KILN_OK;
    };
    g_gf_core = std::make_unique<kiln::gate::GameFunctionsCore>(env);
    kiln::gate::functions::bind(g_gf_core->table());
    g_begin_fake = kiln::gate::functions::ui::popupWindowBegin::set_fake(g_gf_core->table(), &fake_begin);
}
static void sigdb_26430625() {
    g_features = {"ui.popups", "ui.error_popup", "ui.item_viewer_popup"};
    g_symbols = {{"ui/PopupWindowBegin", reinterpret_cast<uintptr_t>(&fake_begin)},
                 {"ui/ItemViewerWindow", reinterpret_cast<uintptr_t>(g_viewer_code)},
                 {"ui/ItemViewerPlace", reinterpret_cast<uintptr_t>(g_viewer_code) + 32}};
    g_constants = {{"ui/popup.subframe", 0x1a0}, {"ui/popup.panel", 0x1a8}, {"ui/node.rect", 0x114},
                   {"ui/sys.popups", 0x120},     {"ui/popups.error", 0x550}};
}

// The game reaching ItemViewerWindow's place call: the tap with rcx = the panel's node, rdx = its {x, y}.
static void place_viewer(const Viewer& v) {
    KilnRegisters r{};
    r.rcx = reinterpret_cast<uintptr_t>(v.node);
    r.rdx = packed(v.x, v.y);
    (void)kiln::gate::functions::ui::itemViewerWindow::tap_place::trigger_for_test(g_gf_core->table(), r);
}

static uint64_t g_frame = 0;
// One UI frame as kiln.ui's GameUiFrame link runs it: begin, the game's frame (the panels it builds, the item tooltips
// it places), the after-frame.
static void ui_frame(std::vector<Panel*> panels, std::vector<Viewer> viewers = {}) {
    kui::popups_frame_begin();
    for (Panel* p : panels) {
        (void)kiln::gate::functions::ui::popupWindowBegin::invoke_for_test(g_gf_core->table(), p->frame, nullptr, nullptr, nullptr);
    }
    for (const Viewer& v : viewers) place_viewer(v);
    kui::popups_after_frame(sys10(), ++g_frame);
}
static KilnUiPopups state(KilnResult* rc = nullptr) {
    KilnUiPopups s{};
    s.size = sizeof s;
    const KilnResult r = kui::popups_state(&s);
    if (rc) *rc = r;
    return s;
}
static bool fresh(bool fail_hooks = false, bool fail_taps = false) {
    kui::popups_reset_for_tests();
    g_fail_hooks = fail_hooks;
    g_fail_taps = fail_taps;
    g_fault_taps = false;
    g_caps.clear();  // a new process: kiln.caps has no report of kiln.ui's yet
    rebuild_gf();
    std::memset(g_panels, 0, sizeof g_panels);
    std::memset(g_system, 0, sizeof g_system);
    std::memset(g_viewer_node, 0, sizeof g_viewer_node);
    g_frame = 0;
    g_begin_calls = 0;
    g_tap_installs = g_tap_unchecked = 0;
    return kui::popups_install();
}

int main() {
    KilnApi api{};
    api.size = sizeof api;
    api.feature = &api_feature;
    api.symbol = &api_symbol;
    api.constant = &api_constant;
    api.service = &api_service;
    kui::g_api = &api;
    KilnResult rc = KILN_OK;

    // ---- off: marks as before ----
    sigdb_26430625();
    g_features.erase("ui.popups");
    CHECK(!fresh());
    ui_frame({&g_panels[0]});
    CHECK(state(&rc).available == 0 && rc == KILN_ERR_UNAVAILABLE && state().flags == 0);
    sigdb_26430625();
    g_constants.erase("ui/node.rect");
    CHECK(!fresh());
    sigdb_26430625();
    g_constants["ui/popup.panel"] = 0x1b0;  // not the child frame's node word: another build's layout
    CHECK(!fresh());
    CHECK(state(&rc).available == 0 && rc == KILN_ERR_UNAVAILABLE);
    sigdb_26430625();
    CHECK(!fresh(/*fail_hooks=*/true));  // the hook refused
    CHECK(state(&rc).available == 0 && rc == KILN_ERR_UNAVAILABLE);

    // ---- on ----
    sigdb_26430625();
    CHECK(fresh());
    CHECK(state(&rc).available == 1 && rc == KILN_OK && state().frame == 0 && state().flags == 0);
    ui_frame({});
    CHECK(state().flags == 0 && state().count == 0 && state().frame == 1);
    // the item menu: a panel at (900, 400) 330 x 180 UI units, through the original builder
    set_rect(g_panels[0], 900, 400, 330, 180);
    ui_frame({&g_panels[0]});
    KilnUiPopups s = state(&rc);
    CHECK(rc == KILN_OK && s.flags == KILN_UI_POPUP_PANEL && s.count == 1 && s.frame == 2);
    CHECK(s.rect[0].x == 900 && s.rect[0].y == 400 && s.rect[0].width == 330 && s.rect[0].height == 180);
    CHECK(g_begin_calls == 1);  // the original ran, once
    // closed: the next frame draws none
    ui_frame({});
    s = state();
    CHECK(s.flags == 0 && s.count == 0 && s.rect[0].width == 0 && s.frame == 3);
    // two panels (a drop-down over a menu)
    set_rect(g_panels[1], 10, 20, 30, 40);
    ui_frame({&g_panels[0], &g_panels[1]});
    s = state();
    CHECK(s.flags == KILN_UI_POPUP_PANEL && s.count == 2 && s.rect[1].x == 10 && s.rect[1].height == 40);
    // its first frame: the node has no layout yet
    ui_frame({&g_panels[2]});
    s = state();
    CHECK(s.flags == (KILN_UI_POPUP_PANEL | KILN_UI_POPUP_UNKNOWN) && s.count == 0);
    // a node pointer the builder did not set (null): unknown, no read through it
    set_rect(g_panels[3], 1, 1, 1, 1);
    std::memset(g_panels[3].frame + 0x1a8, 0, 8);
    ui_frame({&g_panels[3], &g_panels[0]});
    s = state();
    CHECK(s.flags == (KILN_UI_POPUP_PANEL | KILN_UI_POPUP_UNKNOWN) && s.count == 1 && s.rect[0].x == 900);
    // not finite, negative size
    set_rect(g_panels[4], std::numeric_limits<float>::quiet_NaN(), 0, 10, 10);
    ui_frame({&g_panels[4]});
    CHECK(state().flags == (KILN_UI_POPUP_PANEL | KILN_UI_POPUP_UNKNOWN) && state().count == 0);
    set_rect(g_panels[4], 0, 0, -10, 10);
    ui_frame({&g_panels[4]});
    CHECK(state().flags == (KILN_UI_POPUP_PANEL | KILN_UI_POPUP_UNKNOWN));
    // five panels: four rectangles, the fifth unknown
    for (int i = 0; i < 5; ++i) set_rect(g_panels[i], 100.0f * i, 0, 50, 50);
    ui_frame({&g_panels[0], &g_panels[1], &g_panels[2], &g_panels[3], &g_panels[4]});
    s = state();
    CHECK(s.count == KILN_UI_POPUPS_MAX && s.flags == (KILN_UI_POPUP_PANEL | KILN_UI_POPUP_UNKNOWN) && s.rect[3].x == 300);
    // a builder call outside a UI frame is not counted (and the original still runs)
    ui_frame({});
    const int calls = g_begin_calls;
    (void)kiln::gate::functions::ui::popupWindowBegin::invoke_for_test(g_gf_core->table(), g_panels[0].frame, nullptr, nullptr, nullptr);
    CHECK(g_begin_calls == calls + 1);
    kui::popups_after_frame(sys10(), ++g_frame);
    CHECK(state().flags == 0 && state().count == 0);
    // the game's error popup
    g_system[0x10 + 0x120 + 0x550] = 1;
    ui_frame({});
    CHECK(state().flags == KILN_UI_POPUP_ERROR && state().count == 0);
    g_system[0x10 + 0x120 + 0x550] = 0;
    ui_frame({});
    CHECK(state().flags == 0);
    // without ui.error_popup the byte is not read
    sigdb_26430625();
    g_features.erase("ui.error_popup");
    CHECK(fresh());
    g_system[0x10 + 0x120 + 0x550] = 1;
    ui_frame({});
    CHECK(state().flags == 0);

    // ---- the game's floating item tooltip (GitHub issue 360) ----
    sigdb_26430625();
    CHECK(fresh());
    CHECK(g_tap_installs == 1 && g_tap_unchecked == 0);  // the place tap, installed checked
    CHECK(viewer_not_faulted());  // read: the core's row (the sigdb feature) stands
    // a chest open, the cursor on a greatsword: the tooltip right of its slot at (1210, 300), 420 x 610 UI units
    set_viewer_size(420, 610);
    ui_frame({}, {{g_viewer_node, 1210, 300}});
    s = state(&rc);
    CHECK(rc == KILN_OK && s.count == 1 && s.frame == 1);
    CHECK(s.flags == KILN_UI_POPUP_TOOLTIP);  // not a panel: GameScreen.PopupOpen is not about tooltips
    CHECK(s.rect[0].x == 1210 && s.rect[0].y == 300 && s.rect[0].width == 420 && s.rect[0].height == 610);
    // the cursor left the item: the next frame draws no tooltip
    ui_frame({});
    s = state();
    CHECK(s.flags == 0 && s.count == 0 && s.rect[0].width == 0);
    // the tooltip over the item menu's panel: both, in the order the game drew them
    set_rect(g_panels[0], 900, 400, 330, 180);
    ui_frame({&g_panels[0]}, {{g_viewer_node, 100, 50}});
    s = state();
    CHECK(s.flags == (KILN_UI_POPUP_PANEL | KILN_UI_POPUP_TOOLTIP) && s.count == 2);
    CHECK(s.rect[0].x == 900 && s.rect[1].x == 100 && s.rect[1].y == 50 && s.rect[1].height == 610);
    // its first frame: the node has no layout yet; no rectangle and no UNKNOWN (that would blink every mark off
    // whenever a tooltip appears): marks as before for that frame
    set_viewer_size(0, 0);
    ui_frame({}, {{g_viewer_node, 1210, 300}});
    s = state();
    CHECK(s.flags == KILN_UI_POPUP_TOOLTIP && s.count == 0);
    // no node, a not finite position: the same
    set_viewer_size(420, 610);
    ui_frame({}, {{nullptr, 1210, 300}});
    CHECK(state().flags == KILN_UI_POPUP_TOOLTIP && state().count == 0);
    ui_frame({}, {{g_viewer_node, std::numeric_limits<float>::infinity(), 300}});
    CHECK(state().flags == KILN_UI_POPUP_TOOLTIP && state().count == 0);
    // four panels and the tooltip: no room for its rectangle, UNKNOWN as for a fifth panel
    for (int i = 0; i < 4; ++i) set_rect(g_panels[i], 100.0f * i, 0, 50, 50);
    ui_frame({&g_panels[0], &g_panels[1], &g_panels[2], &g_panels[3]}, {{g_viewer_node, 5, 5}});
    s = state();
    CHECK(s.count == KILN_UI_POPUPS_MAX &&
          s.flags == (KILN_UI_POPUP_PANEL | KILN_UI_POPUP_UNKNOWN | KILN_UI_POPUP_TOOLTIP));
    // placed outside a UI frame: not counted
    ui_frame({});
    place_viewer({g_viewer_node, 1210, 300});
    kui::popups_after_frame(sys10(), ++g_frame);
    CHECK(state().flags == 0 && state().count == 0);
    // the tap switched off after a fault (kiln.gate.functions' on_disabled): the tooltip is not read from then on, the
    // panels still are, and the row says faulted (marks are drawn over the tooltip again)
    sigdb_26430625();
    CHECK(fresh());
    set_rect(g_panels[0], 900, 400, 330, 180);
    set_viewer_size(420, 610);
    g_fault_taps = true;
    ui_frame({}, {{g_viewer_node, 1210, 300}});
    CHECK(state().flags == 0 && state().count == 0);
    CHECK(viewer_faulted());
    g_fault_taps = false;
    ui_frame({&g_panels[0]}, {{g_viewer_node, 1210, 300}});
    CHECK(state().flags == KILN_UI_POPUP_PANEL && state().count == 1);
    CHECK(viewer_faulted());
    // feature ui.item_viewer_popup off (a build where the tooltip's code does not match): the panels still work, the
    // tooltip is not read (marks as before), its tap not installed
    sigdb_26430625();
    g_features.erase("ui.item_viewer_popup");
    CHECK(fresh());
    CHECK(g_tap_installs == 0);
    CHECK(viewer_not_faulted());  // the core's row says off and why; kiln.ui adds nothing
    set_rect(g_panels[0], 900, 400, 330, 180);
    set_viewer_size(420, 610);
    ui_frame({&g_panels[0]}, {{g_viewer_node, 1210, 300}});
    CHECK(state().flags == KILN_UI_POPUP_PANEL && state().count == 1);
    // the tap's symbol missing: the same, but the feature resolved, so the row says faulted
    sigdb_26430625();
    g_symbols.erase("ui/ItemViewerPlace");
    CHECK(fresh());
    CHECK(g_tap_installs == 0);
    set_viewer_size(420, 610);
    ui_frame({}, {{g_viewer_node, 1210, 300}});
    CHECK(state().available == 1 && state().flags == 0);
    CHECK(viewer_faulted());
    // the tap refused: the same, the panels still read; the row says faulted
    sigdb_26430625();
    CHECK(fresh(/*fail_hooks=*/false, /*fail_taps=*/true));
    CHECK(viewer_faulted());
    set_rect(g_panels[0], 900, 400, 330, 180);
    set_viewer_size(420, 610);
    ui_frame({&g_panels[0]}, {{g_viewer_node, 1210, 300}});
    CHECK(state().flags == KILN_UI_POPUP_PANEL && state().count == 1);
    // a later start in the same process whose tap goes in takes the fault back and reads the tooltip
    g_fail_taps = false;
    CHECK(kui::popups_install());
    CHECK(g_tap_installs == 1 && viewer_not_faulted());
    ui_frame({&g_panels[0]}, {{g_viewer_node, 1210, 300}});
    CHECK(state().flags == (KILN_UI_POPUP_PANEL | KILN_UI_POPUP_TOOLTIP) && state().count == 2);
    // ui.popups off: the tooltip is not read either (it rides on the popups' frame and node layout)
    sigdb_26430625();
    g_features.erase("ui.popups");
    CHECK(!fresh());
    CHECK(g_tap_installs == 0);
    CHECK(viewer_not_faulted());  // the core's row says off (it requires ui.popups); Kiln.Ui lowers it with ui.popups
    ui_frame({}, {{g_viewer_node, 1210, 300}});
    CHECK(state(&rc).available == 0 && rc == KILN_ERR_UNAVAILABLE && state().flags == 0);
    sigdb_26430625();
    CHECK(fresh());

    // ---- the caller's struct ----
    CHECK(kui::popups_state(nullptr) == KILN_ERR_INVALID_ARGUMENT);
    KilnUiPopups small{};
    small.size = sizeof small - 1;
    CHECK(kui::popups_state(&small) == KILN_ERR_INVALID_ARGUMENT);
    KilnUiPopups big[2]{};
    big[0].size = sizeof big;  // a newer caller's bigger struct: our part, size set to ours
    CHECK(kui::popups_state(big) == KILN_OK && big[0].size == sizeof(KilnUiPopups) && big[0].available == 1);

    // 1B review test 6: after the first bind no *_gf_api() helper looked kiln.gate.functions up again (popups_gf_api)
    CHECK(kiln_test::gf_lookups_while_bound() == 0);

    std::printf("popups host test: %d checks, %d failed\n", g_checks, g_fail);
    kui::popups_reset_for_tests();
    g_begin_fake.reset();
    kiln::gate::functions::bind(nullptr);
    g_gf_core.reset();
    return g_fail ? 1 : 0;
}
