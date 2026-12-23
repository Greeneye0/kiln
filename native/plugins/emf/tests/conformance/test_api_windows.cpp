// SPDX-License-Identifier: MIT
// EMF's v24 window and v26 picture cases as conformance checks of kiln-emf (kiln#215).
//
// The cases and their names are EMF's (matenm and the EMF contributors, MIT; EMF 0.6.24 tests/test_api_windows.cpp).
// There they run through EMF's core state over a fake overlay (open_window / update_window / close_window hooks), the
// dispatcher's step, and a fake picture loader. Here the production api_windows.cpp and v26_model.cpp are linked and
// the calls go through the slots fill_windows() wires. What stands in for EMF's fake overlay is a fake kiln.ui: the
// window is "handed over" when kiln-emf subscribes its frame callback and draws it from there (the title, the widgets
// it draws and the capture flag are what a case reads), a click is the fake button answering true during that frame,
// and a step of the asked world is windows_after_step(). What stands in for the fake picture loader is real PNG files
// under a temporary folder (EMF's folder rules are the production code's) and a fake kiln.ui image_load that reads the
// width out of the PNG header.
//
// A case tagged [differs] asserts what kiln-emf does where that is not what EMF does; the tag's text names the row in
// docs/kiln/emf-parity.md. [differs?] is a difference the parity table does not say is deliberate (the case asserts
// what kiln-emf does today). `conformance_test_api_windows --test-case="*[differs*" --list-test-cases` lists both.
//
// Re-seated (10 of EMF's 12), and extra cases of this file's own (marked in their names).
// Left out (2):
//  - "api v24: the table has window_open, window_update and window_close after change_component", and
//    "api v26: image_load follows offer_remove; the widget struct grew to 64 bytes": only the table's layout and the
//    widget struct's size (tests/abi_test.cpp has the slots); every case here fails if fill_windows() leaves a slot
//    empty.
//
// What is not the same as in EMF's cases, all by the way the code is built, not a behaviour:
//  - A window's CLOSED "at once, with no world running" (EMF's post_window_event is an internal function) is reached
//    through the API: the world ends (windows_world_stopping, BY_CORE) or the mod closes a window whose world is gone.
//  - EMF reads a relative picture path from the folder of the calling DLL. The host stub of GetModuleHandleExW finds no
//    module, so the production fallback is what the case reads: <emf folder>/mods. Paths use "/" on this host.
//  - EMF's refusal wordings come from its overlay hook; kiln-emf words its own, and the case asserts those.
//
// The module statics of api_windows.cpp (the open window, the event queue, the picture list) are reset by the
// world-started hook before each case, except the picture list, which has no reset: each picture case uses its own
// folder, so no two cases load the same file. g_shutdown is never set here (it is for good).
#include <doctest.h>

#include <unistd.h>

#include <cstdarg>
#include <cstdio>
#include <cstring>
#include <filesystem>
#include <fstream>
#include <string>
#include <vector>

#include "emf_internal.h"
#include "services/kiln_ui.h"
#include "v26_model.h"
#include "window_service.h"
#include "../../lua/src/lua_host/window_api.h"

namespace kemf {
const KilnApi* g_api = nullptr;
KilnOwner g_owner = 7;
uint32_t g_side = KILN_SIDE_CLIENT;
Services S;
Paths P;
thread_local Context t_ctx;
static Mod mod;
struct Line {
    const Mod* mod;
    std::string text;
};
static std::vector<Line> g_lines;
static bool g_fault = false;  // a callback that "faults" sets it; guarded() then answers false, as a caught fault does
Mod* caller_mod(const void*) { return &mod; }
Mod* mod_of_address(const void*) { return &mod; }
void unsupported(const Mod* m, const char* fn, const char* why) { g_lines.push_back({m, std::string(fn) + " unsupported: " + (why ? why : "")}); }
void refuse(const Mod* m, const char* fn, const char* why, bool) { g_lines.push_back({m, std::string(fn) + " refused: " + why}); }
void note_call(const char*) {}
void logf(int, const char* fmt, ...) {
    va_list ap;
    va_start(ap, fmt);
    g_lines.push_back({nullptr, vformat(fmt, ap)});
    va_end(ap);
}
void mod_logf(const Mod* m, int, const char* fmt, ...) {
    va_list ap;
    va_start(ap, fmt);
    g_lines.push_back({m, vformat(fmt, ap)});
    va_end(ap);
}
bool guarded(Mod*, const char* what, ThunkFn fn, void* ctx) {
    g_fault = false;
    fn(ctx);
    const bool ok = !g_fault;
    g_fault = false;
    if (!ok) g_lines.push_back({nullptr, std::string(what) + " faulted"});
    return ok;
}
std::wstring to_wide(std::string_view s) { return std::wstring(s.begin(), s.end()); }
std::string to_utf8(const std::wstring& s) { return std::string(s.begin(), s.end()); }
std::string path_utf8(const std::filesystem::path& p) { return p.string(); }
void ui_refresh_demand() {}
static uint64_t g_now = 1000;  // kiln-emf's clock (the consumer's claim runs on it)
uint64_t now_ms() { return g_now; }
// the radial wheel and the markers are other files' work: no wheel is open, nothing to drop
bool wheel_is_open() { return false; }
void wheel_after_step(EmfWorld*, uint8_t) {}
void wheel_world_stopping(uint8_t) {}
void wheel_world_started(uint8_t) {}
void wheel_shutdown() {}
void fill_wheel(EmfApi*) {}
void markers_shutdown() {}
// a fake portrait worker: nothing is ever being drawn
bool portraits_wait(const std::string&) { return true; }
bool portraits_drawing(const std::string&) { return false; }
void portraits_when_drawn(void (*)()) {}
}  // namespace kemf
using namespace kemf;

namespace {

// -------------------------------------------------------------------------------------------------- the core ----
uintptr_t g_worlds[3]{};  // by world kind (EMF_WORLD_SERVER 0, EMF_WORLD_CLIENT 2); 0 = none runs

struct Seen {
    EmfWorld* world;
    uint32_t kind, reason, flags;
    std::string window, key;
    void* user;
};
std::vector<Seen> g_seen;
void record(EmfWorld* w, const EmfUiEvent* e, void* user) {
    g_seen.push_back({w, e->kind, e->reason, e->flags, e->window, e->key, user});
}
void faulting(EmfWorld*, const EmfUiEvent*, void*) { g_fault = true; }

bool logged(const std::string& needle) {
    for (const auto& l : g_lines)
        if (l.text.find(needle) != std::string::npos) return true;
    return false;
}

// ---------------------------------------------------------------------------------------------- the fake kiln.ui ---
KilnUiFrameFn g_frame_fn = nullptr;
KilnUiKeyFn g_key_fn = nullptr;
uint32_t g_capture = 0;
std::string g_click;  // the label of the button that answers "clicked" during the next frame
bool g_player_closes = false;
int g_begins = 0;
std::string g_title;
std::vector<std::string> g_drawn;  // the text of each widget the frame drew, in order
std::string g_last_text;
std::vector<uint32_t> g_loaded;  // the width of each PNG that kiln.ui was asked to decode
KilnHandle g_next_image = 100;

std::string str(KilnStr s) { return std::string(s.ptr ? s.ptr : "", s.ptr ? s.len : 0); }
uint32_t be32(const uint8_t* p) { return (uint32_t(p[0]) << 24) | (uint32_t(p[1]) << 16) | (uint32_t(p[2]) << 8) | p[3]; }

KilnUiApi g_ui{};
void wire_ui() {
    g_ui = {};
    g_ui.header = {sizeof g_ui, KILN_UI_VERSION};
    g_ui.subscribe_frame = [](KilnOwner, KilnUiFrameFn f, void*, KilnHandle* h) -> KilnResult {
        g_frame_fn = f;
        *h = 1;
        return KILN_OK;
    };
    g_ui.subscribe_key = [](KilnOwner, KilnUiKeyFn f, void*, KilnHandle* h) -> KilnResult {
        g_key_fn = f;
        *h = 2;
        return KILN_OK;
    };
    g_ui.unsubscribe = [](KilnHandle) -> KilnResult { return KILN_OK; };
    g_ui.set_capture = [](uint32_t c) { g_capture = c; };
    g_ui.set_next_window_pos = [](float, float, uint32_t, float, float) {};
    g_ui.set_next_window_size = [](float, float, uint32_t) {};
    g_ui.set_next_window_size_constraints = [](float, float, float, float) {};
    g_ui.begin = [](KilnStr title, bool* open, uint32_t) {
        ++g_begins;
        g_title = str(title);
        *open = !g_player_closes;
        return !g_player_closes;
    };
    g_ui.end = [] {};
    g_ui.push_id = [](KilnStr) {};
    g_ui.pop_id = [] {};
    g_ui.same_line = [](float, float) {};
    g_ui.text_wrapped = [](KilnStr t) { g_drawn.push_back(str(t)); };
    g_ui.text_colored = [](uint32_t, KilnStr t) { g_drawn.push_back(str(t)); };
    g_ui.text_disabled = [](KilnStr t) { g_drawn.push_back(str(t)); };
    g_ui.separator_text = [](KilnStr t) { g_drawn.push_back(str(t)); };
    g_ui.separator = [] {};
    g_ui.button = [](KilnStr label, float, float) {
        g_drawn.push_back(str(label));
        return !g_click.empty() && str(label) == g_click;
    };
    g_ui.selectable = [](KilnStr label, bool) {
        g_drawn.push_back(str(label));
        return !g_click.empty() && str(label) == g_click;
    };
    g_ui.is_item_clicked = [](uint32_t) { return false; };
    g_ui.is_item_hovered = [] { return false; };
    g_ui.set_tooltip = [](KilnStr) {};
    g_ui.dummy = [](float, float) {};
    g_ui.progress_bar = [](float, float, float, KilnStr) {};
    g_ui.image = [](KilnHandle, float, float) {};
    g_ui.image_button = [](KilnStr, KilnHandle, float, float) { return false; };
    g_ui.image_free = [](KilnHandle) {};
    g_ui.image_load = [](KilnOwner, const void* png, size_t len) -> KilnHandle {
        if (len < 24) return 0;
        g_loaded.push_back(be32(static_cast<const uint8_t*>(png) + 16));
        return g_next_image++;
    };
}

// one frame of the overlay: this is where kiln-emf draws the open window and where a click is seen
void frame() {
    REQUIRE(g_frame_fn != nullptr);
    KilnUiFrame fr{};
    fr.size = sizeof fr;
    fr.width = 1920;
    fr.height = 1080;
    fr.dpi_scale = 1.0f;
    g_drawn.clear();
    g_begins = 0;
    g_frame_fn(&fr, nullptr);
}

struct Def {
    EmfUiWidget widgets[2]{};
    EmfWindowDef def{};
    Def(const char* id = "test.stable", EmfUiCallback cb = record) {
        widgets[0].type = EMF_UI_BUTTON;
        widgets[0].key = "call";
        widgets[0].text = "Call";
        widgets[1].type = EMF_UI_TEXT;
        widgets[1].text = "Wolf 2 rests";
        def.size = sizeof def;
        def.id = id;
        def.title = "Beasts";
        def.widgets = widgets;
        def.count = 2;
        def.widget_size = sizeof(EmfUiWidget);
        def.world_kind = EMF_WORLD_SERVER;
        def.cb = cb;
        def.user = this;
    }
};

struct Fixture {
    KilnApi api{};
    EmfApi table{};
    Fixture(bool world = true, bool overlay = true) {
        static const bool wired = (wire_ui(), true);
        (void)wired;
        g_lines.clear();
        g_seen.clear();
        g_fault = false;
        g_click.clear();
        g_player_closes = false;
        g_drawn.clear();
        g_title.clear();
        g_begins = 0;
        g_capture = 0;
        window_service()->claim(0);  // no consumer (Kiln.Ui) unless a case attaches one
        g_worlds[EMF_WORLD_SERVER] = world ? 0x1000 : 0;  // EMF's fixture: only a server world runs
        g_worlds[EMF_WORLD_CLIENT] = 0;
        api.world = [](uint32_t kind) { return kind < 3 ? g_worlds[kind] : uintptr_t{0}; };
        api.on_tick_thread = [] { return true; };
        g_api = &api;
        g_side = KILN_SIDE_CLIENT;
        S.ui = overlay ? &g_ui : nullptr;
        // what is left of an earlier case (an open window, queued events) goes with a new world
        windows_world_started(EMF_WORLD_SERVER);
        windows_world_started(EMF_WORLD_CLIENT);
        g_seen.clear();
        table.size = sizeof table;
        table.version = EMF_API_VERSION;
        fill_windows(&table);
        REQUIRE(table.window_open);
        REQUIRE(table.window_update);
        REQUIRE(table.window_close);
        REQUIRE(table.image_load);
        P.emf = std::filesystem::temp_directory_path() / ("kemf-windows-" + std::to_string(getpid()));
    }
    ~Fixture() {
        windows_world_stopping(EMF_WORLD_SERVER);
        windows_world_stopping(EMF_WORLD_CLIENT);
        S.ui = nullptr;
        g_api = nullptr;
        std::error_code ec;  // the picture cases' files
        std::filesystem::remove_all(std::filesystem::temp_directory_path() / ("kemf-windows-" + std::to_string(getpid())), ec);
    }
    EmfWorld* w() { return reinterpret_cast<EmfWorld*>(g_worlds[EMF_WORLD_SERVER]); }
    // the next step of the asked world
    void step(uint8_t kind = EMF_WORLD_SERVER) { windows_after_step(reinterpret_cast<EmfWorld*>(g_worlds[kind]), kind); }
};

// a PNG header with the given size (all kiln-emf reads before kiln.ui decodes it), padded to 32 bytes
std::string png(uint32_t width, uint32_t height) {
    std::string s("\x89PNG\r\n\x1a\n\0\0\0\x0d" "IHDR", 16);
    for (uint32_t v : {width, height})
        for (int shift = 24; shift >= 0; shift -= 8) s.push_back(static_cast<char>((v >> shift) & 0xFF));
    s.append(8, '\0');
    return s;
}
void write(const std::filesystem::path& file, const std::string& bytes) {
    std::filesystem::create_directories(file.parent_path());
    std::ofstream(file, std::ios::binary) << bytes;
}

}  // namespace

TEST_CASE("window_open: a good window reaches the overlay with the caller's module; refused and logged otherwise") {
    {
        Def d;
        Fixture f;
        CHECK(f.table.window_open(&d.def));
        frame();  // the overlay draws it
        CHECK(g_begins == 1);
        CHECK(g_title.find("Beasts") == 0u);
        CHECK(g_drawn == std::vector<std::string>{"Call", "Wolf 2 rests"});  // its two widgets
        CHECK(g_capture == 1u);  // the overlay takes the mouse and keyboard while it is open
        bool opened_for_caller = false;
        for (const auto& l : g_lines)
            if (l.text.find("window test.stable opened") != std::string::npos && l.mod == &mod) opened_for_caller = true;
        CHECK(opened_for_caller);  // under the caller's module (this test's mod)
        Def bad("test stable");
        CHECK_FALSE(f.table.window_open(&bad.def));
        CHECK(logged("id"));
        // EMF's fake overlay says "another mod's window is open"; kiln-emf has one window at a time of its own
        Def other("test.other");
        CHECK_FALSE(f.table.window_open(&other.def));
        CHECK(logged("another window is open (test.stable)"));
        CHECK(f.table.window_close("test.stable"));
    }
    {
        Def d;
        Fixture f(true, false);  // no overlay (kiln.ui is not there)
        CHECK_FALSE(f.table.window_open(&d.def));
        CHECK(logged("overlay"));
        g_lines.clear();
        S.ui = &g_ui;
        g_side = KILN_SIDE_SERVER;  // a dedicated server
        CHECK_FALSE(f.table.window_open(&d.def));
        CHECK(logged("overlay"));
        g_side = KILN_SIDE_CLIENT;
    }
    {
        Def d;
        Fixture f(false);  // the main menu: no world runs
        CHECK_FALSE(f.table.window_open(&d.def));
        CHECK(logged("no server world"));
        frame();
        CHECK(g_begins == 0);  // nothing was handed to the overlay
    }
}

TEST_CASE("window events: a click and CLOSED reach the callback after the next step of the asked world") {
    Def d;
    Fixture f;
    REQUIRE(f.table.window_open(&d.def));
    g_click = "Call";
    frame();  // the player clicks the button
    CHECK(g_seen.empty());  // not before the world's step
    g_click.clear();
    f.step();
    REQUIRE(g_seen.size() == 1u);
    CHECK(g_seen[0].kind == EMF_UI_CLICK);
    CHECK(g_seen[0].window == "test.stable");
    CHECK(g_seen[0].key == "call");
    CHECK(g_seen[0].world == f.w());
    CHECK(g_seen[0].user == &d);
    CHECK(f.table.window_close("test.stable"));
    CHECK_FALSE(f.table.window_close("test.stable"));  // not open any more
    f.step();
    REQUIRE(g_seen.size() == 2u);
    CHECK(g_seen[1].kind == EMF_UI_CLOSED);
    CHECK(g_seen[1].reason == EMF_UI_BY_MOD);
    CHECK(g_seen[1].key.empty());
    CHECK(g_seen[1].flags == 0u);
}

TEST_CASE("window_open with the open window's id: the replaced window's callback gets CLOSED (by the mod)") {
    Def first, second;
    Fixture f;
    REQUIRE(f.table.window_open(&first.def));
    REQUIRE(f.table.window_open(&second.def));
    f.step();
    REQUIRE(g_seen.size() == 1u);
    CHECK(g_seen[0].kind == EMF_UI_CLOSED);
    CHECK(g_seen[0].reason == EMF_UI_BY_MOD);
    CHECK(g_seen[0].user == &first);
}

TEST_CASE("window events: CLOSED with no world running comes at once with EMF_UI_NO_WORLD; a click is dropped") {
    // EMF posts the event with no world running. Here the world ends under an open window (windows_world_stopping:
    // BY_CORE), or the mod closes a window whose world is gone (BY_MOD): the CLOSED is delivered inside the call.
    {
        Def d;
        Fixture f;
        REQUIRE(f.table.window_open(&d.def));
        g_click = "Call";
        frame();  // a click is queued for the next step...
        g_click.clear();
        CHECK(g_seen.empty());
        windows_world_stopping(EMF_WORLD_SERVER);  // ...and the world ends first
        REQUIRE(g_seen.size() == 1u);
        CHECK(g_seen[0].kind == EMF_UI_CLOSED);
        CHECK(g_seen[0].world == nullptr);
        CHECK(g_seen[0].flags == EMF_UI_NO_WORLD);
        CHECK(g_seen[0].reason == EMF_UI_BY_CORE);
        g_worlds[EMF_WORLD_SERVER] = 0;
        windows_after_step(reinterpret_cast<EmfWorld*>(uintptr_t{0x1000}), EMF_WORLD_SERVER);
        CHECK(g_seen.size() == 1u);  // the click is gone, not delivered later
    }
    {
        Def d;
        Fixture f;
        REQUIRE(f.table.window_open(&d.def));
        g_worlds[EMF_WORLD_SERVER] = 0;  // the world is gone and nothing told the windows yet
        CHECK(f.table.window_close("test.stable"));
        REQUIRE(g_seen.size() == 1u);
        CHECK(g_seen[0].kind == EMF_UI_CLOSED);
        CHECK(g_seen[0].world == nullptr);
        CHECK(g_seen[0].flags == EMF_UI_NO_WORLD);
        CHECK(g_seen[0].reason == EMF_UI_BY_MOD);
    }
}

TEST_CASE("window events: a callback that faults is caught and logged; the next event still comes") {
    // EMF queues two windows' events; kiln-emf has one window at a time, so the faulting window's CLOSED and a second
    // window's CLOSED wait in the queue together.
    Def bad("test.bad", faulting), good("test.good", record);
    Fixture f;
    REQUIRE(f.table.window_open(&bad.def));
    CHECK(f.table.window_close("test.bad"));
    REQUIRE(f.table.window_open(&good.def));
    CHECK(f.table.window_close("test.good"));
    f.step();
    CHECK(logged("faulted"));
    CHECK(g_seen.size() == 1u);
    CHECK(g_seen[0].window == "test.good");
}

TEST_CASE("window_update: new contents for the open window; false when it is not open, without a log line") {
    Def d;
    Fixture f;
    CHECK_FALSE(f.table.window_update(&d.def));
    REQUIRE(f.table.window_open(&d.def));
    d.widgets[1].text = "Wolf 2 is ready";
    d.def.cb = nullptr;  // an update needs none
    CHECK(f.table.window_update(&d.def));
    frame();
    CHECK(g_drawn == std::vector<std::string>{"Call", "Wolf 2 is ready"});
    const size_t lines = g_lines.size();
    Def other("test.other");
    CHECK_FALSE(f.table.window_update(&other.def));
    CHECK(g_lines.size() == lines);
}

TEST_CASE("window_update keeps the event world chosen on open in a remote game, extra case") {
    Def opened, update;
    Fixture f(false);  // visiting another player's world, only the client steps
    g_worlds[EMF_WORLD_CLIENT] = 0x2000;
    opened.def.world_kind = EMF_WORLD_CLIENT;
    REQUIRE(f.table.window_open(&opened.def));
    // The C++ Window::update helper creates a fresh definition with world_kind zero (server).
    update.widgets[0].text = "Recall";
    update.def.cb = faulting;
    REQUIRE(f.table.window_update(&update.def));
    CHECK_FALSE(logged("events on the server world"));
    g_click = "Recall";
    frame();
    CHECK(g_seen.empty());
    f.step(EMF_WORLD_CLIENT);
    REQUIRE(g_seen.size() == 1u);
    CHECK(g_seen[0].kind == EMF_UI_CLICK);
    CHECK(g_seen[0].key == "call");
    CHECK(g_seen[0].user == &opened);
    CHECK(g_seen[0].world == reinterpret_cast<EmfWorld*>(g_worlds[EMF_WORLD_CLIENT]));
    REQUIRE(f.table.window_close(opened.def.id));
    CHECK(g_seen.size() == 1u);
    f.step(EMF_WORLD_CLIENT);
    REQUIRE(g_seen.size() == 2u);
    CHECK(g_seen[1].kind == EMF_UI_CLOSED);
    CHECK(g_seen[1].flags == 0u);
    CHECK(g_seen[1].user == &opened);
    CHECK(g_seen[1].world == g_seen[0].world);
}

TEST_CASE("window_update keeps world shutdown tied to the opening lifetime, extra case") {
    Def opened, update;
    Fixture f;
    g_worlds[EMF_WORLD_CLIENT] = 0x2000;
    REQUIRE(f.table.window_open(&opened.def));
    update.def.world_kind = EMF_WORLD_CLIENT;
    REQUIRE(f.table.window_update(&update.def));
    windows_world_stopping(EMF_WORLD_CLIENT);
    CHECK(g_seen.empty());
    CHECK(g_capture == 1u);
    windows_world_stopping(EMF_WORLD_SERVER);
    REQUIRE(g_seen.size() == 1u);
    CHECK(g_seen[0].kind == EMF_UI_CLOSED);
    CHECK(g_seen[0].reason == EMF_UI_BY_CORE);
    CHECK(g_seen[0].flags == EMF_UI_NO_WORLD);
    CHECK(g_seen[0].user == &opened);
    CHECK(g_capture == 0u);
}

TEST_CASE("selected buttons keep their natural width and same-line neighbors, extra case") {
    Def d;
    KilnUiApi ui{};
    Fixture f;
    ui = g_ui;
    S.ui = &ui;
    static std::vector<std::string> layout;
    static uint32_t tint;
    static std::string last_button;
    static std::string right_click;
    layout.clear();
    tint = 0;
    right_click.clear();
    ui.look_info = [](KilnUiLookInfo* out) -> KilnResult {
        CHECK(out->size == sizeof *out);
        out->role_count = KILN_UI_ROLE_COUNT;
        out->roles[KILN_UI_ROLE_HEADER] = 0x715930ff;
        return KILN_OK;
    };
    ui.push_color = [](uint32_t slot, uint32_t color) {
        CHECK(slot == KILN_UI_COLOR_BUTTON);
        CHECK(tint == 0u);
        tint = color;
    };
    ui.pop_color = [](uint32_t n) {
        CHECK(n == 1u);
        CHECK(tint != 0u);
        tint = 0;
    };
    ui.same_line = [](float, float) { layout.emplace_back("same"); };
    ui.button = [](KilnStr label, float w, float h) {
        CHECK(w == 0);
        CHECK(h == 0);
        last_button = str(label);
        if (tint) CHECK(tint == 0x715930ffu);
        layout.push_back((tint ? "lit " : "button ") + last_button);
        return last_button == g_click;
    };
    ui.selectable = [](KilnStr label, bool selected) {
        layout.push_back((selected ? "selected row " : "row ") + str(label));
        return false;
    };
    ui.is_item_clicked = [](uint32_t button) {
        return button == KILN_UI_MOUSE_RIGHT && !right_click.empty() && last_button == right_click;
    };
    d.widgets[0].flags = EMF_UI_SELECTED;
    d.widgets[1].type = EMF_UI_BUTTON;
    d.widgets[1].key = "stay";
    d.widgets[1].text = "Stay";
    d.widgets[1].flags = EMF_UI_SAME_LINE;
    REQUIRE(f.table.window_open(&d.def));
    g_click = "Stay";
    frame();
    CHECK(layout == std::vector<std::string>{"lit Call", "same", "button Stay"});
    CHECK(tint == 0u);
    f.step();
    REQUIRE(g_seen.size() == 1u);
    CHECK(g_seen.back().key == "stay");
    layout.clear();
    g_click.clear();
    right_click = "Call";
    frame();
    f.step();
    REQUIRE(g_seen.size() == 2u);
    CHECK(g_seen.back().kind == EMF_UI_RIGHT_CLICK);
    CHECK(g_seen.back().key == "call");
    right_click.clear();
    g_click = "Call";
    frame();
    f.step();
    REQUIRE(g_seen.size() == 3u);
    CHECK(g_seen.back().kind == EMF_UI_CLICK);
    CHECK(g_seen.back().key == "call");
    d.widgets[0].flags |= EMF_UI_DISABLED;
    REQUIRE(f.table.window_update(&d.def));
    frame();
    f.step();
    CHECK(g_seen.size() == 3u);
    // Older tables lack color pushes. Keep the button hit box and leave rows full-width.
    ui.header.size = offsetof(KilnUiApi, push_color);
    d.widgets[0].flags = EMF_UI_SELECTED;
    d.widgets[1].type = EMF_UI_ROW;
    d.widgets[1].flags = EMF_UI_SELECTED;
    REQUIRE(f.table.window_update(&d.def));
    layout.clear();
    frame();
    CHECK(layout == std::vector<std::string>{"button Call", "selected row Stay"});
    f.step();
    REQUIRE(g_seen.size() == 4u);
    CHECK(g_seen.back().key == "call");
}

TEST_CASE("window events: a click for a window that closed is dropped, never delivered after its CLOSED [differs] (window_open, window_update, window_close (24): by design, a click queued before the close is delivered ahead of CLOSED)") {
    // EMF: a click queued before the window closed is dropped at the step (the window's token is cleared when it
    // closes), so only CLOSED comes. kiln-emf: the window's end is marked when its CLOSED is delivered, so a click that
    // was queued before the close is delivered ahead of the CLOSED, in the order of the queue; nothing comes after it.
    Def d;
    Fixture f;
    REQUIRE(f.table.window_open(&d.def));
    g_click = "Call";
    frame();  // queued for the next step
    g_click.clear();
    CHECK(f.table.window_close("test.stable"));  // the CLOSED is queued behind it
    frame();  // the window is gone: no widget is drawn, no click can be made
    CHECK(g_begins == 0);
    f.step();
    REQUIRE(g_seen.size() == 2u);
    CHECK(g_seen[0].kind == EMF_UI_CLICK);  // EMF: dropped
    CHECK(g_seen[1].kind == EMF_UI_CLOSED);
    f.step();
    CHECK(g_seen.size() == 2u);  // nothing after the CLOSED
}

TEST_CASE("window_open: refused when no world of the asked kind runs (its events would never come)") {
    Def d;
    Fixture f;  // only a server world runs
    d.def.world_kind = EMF_WORLD_CLIENT;
    CHECK_FALSE(f.table.window_open(&d.def));
    CHECK(logged("client"));
    frame();
    CHECK(g_begins == 0);  // nothing was handed to the overlay
    d.def.world_kind = EMF_WORLD_SERVER;
    CHECK(f.table.window_open(&d.def));
}

TEST_CASE("image_load: a mod's path is read from its own folder, portrait:<key> from EMF's portrait cache") {
    Fixture f;
    g_loaded.clear();
    // the picture files: a mod's own, an absolute one, and a portrait folder of two frames
    const std::filesystem::path root = P.emf / "case-image-load";
    P.emf = root;
    write(root / "mods" / "pics" / "wolf.png", png(11, 5));
    write(root / "abs" / "X" / "a.png", png(12, 5));
    write(root / "cache" / "portraits" / "wolf_t1" / "0.png", png(13, 5));
    write(root / "cache" / "portraits" / "wolf_t1" / "1.png", png(13, 5));
    std::filesystem::create_directories(root / "mods" / "broken");  // a folder with no .png files
    const EmfApi* api = &f.table;
    const uint32_t wolf = api->image_load("pics/wolf.png");
    CHECK(wolf != 0u);
    CHECK(g_loaded == std::vector<uint32_t>{11});  // read from <the caller's folder>/pics/wolf.png
    CHECK(api->image_load("pics/wolf.png") == wolf);  // one picture per file
    CHECK(g_loaded.size() == 1u);
    const std::string abs = (root / "abs" / "X" / "a.png").string();
    const uint32_t a = api->image_load(abs.c_str());
    CHECK(a != 0u);
    CHECK(a != wolf);
    CHECK(g_loaded == std::vector<uint32_t>{11, 12});
    // the key is the full path, lower case: the same file spelled in another case is the same picture
    std::string shouted = abs;
    for (char& c : shouted) c = static_cast<char>(std::toupper(static_cast<unsigned char>(c)));
    CHECK(api->image_load(shouted.c_str()) == a);
    CHECK(g_loaded.size() == 2u);
    const uint32_t portrait = api->image_load("portrait:wolf_t1");
    CHECK(portrait != 0u);
    CHECK(g_loaded == std::vector<uint32_t>{11, 12, 13, 13});  // both frames of the folder
    CHECK(api->image_load("portrait:wolf_t1") == portrait);
    CHECK(api->image_load("portrait:../secrets") == 0u);  // a key is A-Z a-z 0-9 _ . - only
    CHECK(api->image_load("portrait:") == 0u);
    CHECK(api->image_load("portrait:wolf.") == 0u);  // as the portrait cache: no trailing dot,
    CHECK(api->image_load("portrait:CON") == 0u);    // no Windows device names
    CHECK(api->image_load("portrait:nul.png") == 0u);
    CHECK(api->image_load("portrait:com1") == 0u);
    CHECK(g_loaded.size() == 4u);  // none of those reached kiln.ui
    CHECK(api->image_load(nullptr) == 0u);
    CHECK(api->image_load("") == 0u);
    g_lines.clear();
    CHECK(api->image_load("broken") == 0u);
    CHECK(logged("image_load"));
    CHECK(logged("no .png files"));
    g_lines.clear();
    CHECK(api->image_load("broken") == 0u);  // a refusal is logged once per path
    CHECK_FALSE(logged("image_load"));
}

TEST_CASE("image_load: 0 without the in-game overlay (a dedicated server, or the overlay off)") {
    Fixture f(true, false);
    P.emf = std::filesystem::temp_directory_path() / ("kemf-windows-" + std::to_string(getpid())) / "case-no-overlay";
    write(P.emf / "mods" / "pics" / "wolf.png", png(14, 5));
    g_lines.clear();
    g_loaded.clear();
    CHECK(f.table.image_load("pics/wolf.png") == 0u);
    CHECK(logged("overlay"));
    CHECK(g_loaded.empty());
}

TEST_CASE("window close shortcuts defer to chat and Kiln focus, extra case") {
    Def d;
    KilnUiApi ui{};
    Fixture f;
    ui = g_ui;
    S.ui = &ui;
    static bool blocked;
    blocked = true;
    ui.mod_keys_blocked = [] { return blocked; };
    d.def.close_key = 'H';
    REQUIRE(f.table.window_open(&d.def));
    REQUIRE(g_key_fn != nullptr);
    KilnUiKey k{};
    k.down = 1;
    k.vk = 'H';
    CHECK_FALSE(g_key_fn(&k, nullptr));  // H belongs to chat
    k.vk = 0x1B;
    CHECK_FALSE(g_key_fn(&k, nullptr));  // Escape dismisses the focused panel first
    f.step();
    CHECK(g_capture == 1u);
    CHECK(g_seen.empty());
    blocked = false;
    k.vk = 'H';
    CHECK(g_key_fn(&k, nullptr));
    f.step();
    REQUIRE(g_seen.size() == 1u);
    CHECK(g_seen[0].kind == EMF_UI_CLOSED);
    CHECK(g_seen[0].reason == EMF_UI_BY_PLAYER);
    // An older kiln.ui may stop just before mod_keys_blocked. Never consult the missing slot.
    blocked = true;
    ui.header.size = offsetof(KilnUiApi, mod_keys_blocked);
    REQUIRE(f.table.window_open(&d.def));
    CHECK(g_key_fn(&k, nullptr));
    f.step();
    CHECK(g_seen.size() == 2u);
}

TEST_CASE("window events: the player's Esc closes the window and its callback gets CLOSED (by the player), extra case") {
    // not an EMF case: the overlay's own close paths (EMF's overlay tests have them); here kiln.ui's key callback and
    // a frame in which the player closed the window with its X
    Def d;
    Fixture f;
    REQUIRE(f.table.window_open(&d.def));
    frame();
    REQUIRE(g_key_fn != nullptr);
    KilnUiKey k{};
    k.vk = 0x1B;  // Esc
    k.down = 1;
    CHECK(g_key_fn(&k, nullptr));  // the key is kept from the game
    f.step();
    REQUIRE(g_seen.size() == 1u);
    CHECK(g_seen[0].kind == EMF_UI_CLOSED);
    CHECK(g_seen[0].reason == EMF_UI_BY_PLAYER);
    CHECK(g_seen[0].user == &d);
    CHECK(g_capture == 0u);  // the mouse and keyboard go back to the game
    CHECK_FALSE(f.table.window_close("test.stable"));
    // the X: the frame's begin() says the window was closed
    REQUIRE(f.table.window_open(&d.def));
    g_player_closes = true;
    frame();
    g_player_closes = false;
    f.step();
    REQUIRE(g_seen.size() == 2u);
    CHECK(g_seen[1].kind == EMF_UI_CLOSED);
    CHECK(g_seen[1].reason == EMF_UI_BY_PLAYER);
    CHECK_FALSE(f.table.window_update(&d.def));  // not open: not reopened by an update
}

// ------------------------------------------------------------------------------- kiln.emf.window (kiln#417) ----
namespace {
struct Typed {
    EmfWorld* world;
    std::string window, key, text;
    void* user;
};
std::vector<Typed> g_typed;
void typed(EmfWorld* w, const char* window, const char* key, const char* text, void* user) {
    g_typed.push_back({w, window, key, text, user});
}

// A window in the game's look: two list rows, a detail pane with a heading, a text box and a button, and two actions.
struct Card {
    EmfUiWidget rows[2]{}, detail[3]{}, actions[2]{};
    emf::lua::WindowLookRow row_more[2]{}, detail_more[3]{};
    EmfWindowDef def{};
    emf::lua::WindowLookDef more{};
    Card() {
        rows[0].type = EMF_UI_ROW;
        rows[0].key = "beast.Fang";
        rows[0].text = "Fang";
        rows[0].flags = EMF_UI_SELECTED;
        row_more[0].subtitle = "wolf, loyalty 3";
        row_more[0].trailing = "at home";
        row_more[0].badge = "Active";
        rows[1].type = EMF_UI_ROW;
        rows[1].key = "beast.Rex";
        rows[1].text = "Rex";
        rows[1].flags = EMF_UI_DISABLED;
        detail[0].type = EMF_UI_HEADING;
        detail[0].text = "Fang";
        detail_more[0].subtitle = "Wolf, level 10";
        detail[1].type = EMF_UI_TEXT;
        detail[1].key = "name";
        detail[1].text = "Fang";
        detail_more[1].input = 1;
        detail_more[1].hint = "New name";
        detail_more[1].max = 5;
        detail[2].type = EMF_UI_BUTTON;
        detail[2].key = "rename";
        detail[2].text = "Rename";
        detail[2].flags = EMF_UI_SAME_LINE;
        def.size = sizeof def;
        def.id = "test.stable";
        def.title = "Beasts";
        def.widgets = rows;
        def.count = 2;
        def.widget_size = sizeof(EmfUiWidget);
        def.world_kind = EMF_WORLD_SERVER;
        def.cb = record;
        def.user = this;
        more.size = sizeof more;
        more.look = emf::lua::kWindowLookGame;
        more.counter = "Active 1/2";
        more.rows = row_more;
        more.detail = detail;
        more.detail_rows = detail_more;
        more.detail_count = 3;
        actions[0].type = EMF_UI_BUTTON;
        actions[0].key = "call";
        actions[0].text = "Call";
        actions[1].type = EMF_UI_BUTTON;
        actions[1].key = "release";
        actions[1].text = "Release";
        actions[1].flags = EMF_UI_SAME_LINE;
        more.actions = actions;
        more.actions_count = 2;
        more.input = typed;
    }
};

struct Shot {
    KilnEmfWindowItem items[KILN_EMF_WINDOW_MAX_ITEMS];
    char text[8192];
    KilnEmfWindowSnapshot s{};
    KilnResult result;
    Shot() {
        s.size = sizeof s;
        s.items = items;
        s.item_capacity = KILN_EMF_WINDOW_MAX_ITEMS;
        s.text = text;
        s.text_capacity = sizeof text;
        result = window_service()->snapshot(&s);
    }
    std::string str(KilnEmfWindowText t) const { return std::string(text + t.offset, t.length); }
};
const emf::lua::WindowLookApi* look_api() { return static_cast<const emf::lua::WindowLookApi*>(window_look_api()); }
KilnStr ks(const char* s) { return KilnStr{s, std::strlen(s)}; }
}  // namespace

TEST_CASE("kiln.emf.window: the tables are whole; the game look is known everywhere and shown only under a consumer's claim") {
    Fixture f;
    const KilnEmfWindowApi* svc = window_service();
    REQUIRE(svc);
    CHECK(svc->header.size == sizeof(KilnEmfWindowApi));
    CHECK(svc->header.version == KILN_EMF_WINDOW_VERSION);
    const emf::lua::WindowLookApi* look = look_api();
    REQUIRE(look);
    CHECK(look->size == sizeof(emf::lua::WindowLookApi));
    CHECK(look->version == 1u);
    const uint32_t known = emf::lua::kWindowLooksGame, shown = known | emf::lua::kWindowLooksGameShown;
    CHECK(look->looks() == known);
    svc->claim(1);
    CHECK(look->looks() == shown);
    g_now += KILN_EMF_WINDOW_CLAIM_MS + 1;  // not renewed
    CHECK(look->looks() == known);
    svc->claim(1);
    g_side = KILN_SIDE_SERVER;  // a dedicated server draws nothing, and still says what it understands
    CHECK(look->looks() == known);
    g_side = KILN_SIDE_CLIENT;
    Shot shot;  // no window
    CHECK(shot.result == KILN_OK);
    CHECK(shot.s.open == 0u);
    CHECK(shot.s.item_count == 0u);
}

TEST_CASE("kiln.emf.window: with a claim the consumer gets the window and kiln-emf neither draws it nor takes the input") {
    Fixture f;
    Card c;
    const KilnEmfWindowApi* svc = window_service();
    svc->claim(1);
    const uint32_t before = svc->generation();
    REQUIRE(look_api()->open(&c.def, &c.more));
    CHECK(svc->generation() != before);
    CHECK(logged("window test.stable opened: \"Beasts\", 2 widgets and 3 in the detail pane and 2 actions, the game look"));
    frame();
    CHECK(g_begins == 0);    // Kiln.Ui draws it
    CHECK(g_capture == 0u);  // and its screen has the mouse and keyboard
    Shot shot;
    REQUIRE(shot.result == KILN_OK);
    const KilnEmfWindowSnapshot& s = shot.s;
    CHECK(s.open == 1u);
    CHECK(s.serial != 0u);
    CHECK(s.generation == svc->generation());
    CHECK(shot.str(s.id) == "test.stable");
    CHECK(shot.str(s.title) == "Beasts");
    CHECK(shot.str(s.counter) == "Active 1/2");
    REQUIRE(s.item_count == 7u);
    const KilnEmfWindowItem* i = shot.items;
    CHECK(i[0].type == EMF_UI_ROW);
    CHECK(i[0].pane == KILN_EMF_WINDOW_PANE_ROWS);
    CHECK(i[0].flags == EMF_UI_SELECTED);
    CHECK(shot.str(i[0].key) == "beast.Fang");
    CHECK(shot.str(i[0].text) == "Fang");
    CHECK(shot.str(i[0].subtitle) == "wolf, loyalty 3");
    CHECK(shot.str(i[0].trailing) == "at home");
    CHECK(shot.str(i[0].badge) == "Active");
    CHECK(i[1].flags == EMF_UI_DISABLED);
    CHECK(i[2].type == EMF_UI_HEADING);
    CHECK(i[2].pane == KILN_EMF_WINDOW_PANE_DETAIL);
    CHECK(shot.str(i[2].subtitle) == "Wolf, level 10");
    CHECK(i[3].flags == KILN_EMF_WINDOW_ITEM_INPUT);
    CHECK(shot.str(i[3].key) == "name");
    CHECK(shot.str(i[3].text) == "Fang");
    CHECK(shot.str(i[3].hint) == "New name");
    CHECK(i[3].max == 5u);
    CHECK(i[4].type == EMF_UI_BUTTON);
    CHECK(i[4].flags == EMF_UI_SAME_LINE);
    CHECK(i[4].pane == KILN_EMF_WINDOW_PANE_DETAIL);
    CHECK(i[5].type == EMF_UI_BUTTON);
    CHECK(i[5].pane == KILN_EMF_WINDOW_PANE_ACTIONS);
    CHECK(shot.str(i[5].key) == "call");
    CHECK(shot.str(i[6].text) == "Release");

    // too small a buffer: the sizes, nothing else
    KilnEmfWindowSnapshot small{};
    small.size = sizeof small;
    CHECK(svc->snapshot(&small) == KILN_ERR_BUFFER_TOO_SMALL);
    CHECK(small.item_count == 7u);
    CHECK(small.text_used == s.text_used);
    CHECK(small.open == 0u);

    // what the player did comes back as events on the window's world thread
    CHECK(svc->event(s.serial, EMF_UI_CLICK, ks("rename"), ks("")) == KILN_OK);
    CHECK(svc->event(s.serial, KILN_EMF_WINDOW_EVENT_INPUT, ks("name"), ks("F\xC3\xA4nrir the long")) == KILN_OK);
    CHECK(svc->event(s.serial, EMF_UI_CLICK, ks("release"), ks("")) == KILN_OK);  // an action
    CHECK(g_seen.empty());
    CHECK(g_typed.empty());
    g_typed.clear();
    f.step();
    REQUIRE(g_seen.size() == 2u);
    CHECK(g_seen[0].kind == EMF_UI_CLICK);
    CHECK(g_seen[0].key == "rename");
    CHECK(g_seen[0].world == f.w());
    CHECK(g_seen[1].key == "release");
    REQUIRE(g_typed.size() == 1u);
    CHECK(g_typed[0].key == "name");
    CHECK(g_typed[0].text == "F\xC3\xA4nri");  // five characters, the two-byte one whole
    CHECK(g_typed[0].window == "test.stable");
    CHECK(g_typed[0].user == &c);
    CHECK(g_typed[0].world == f.w());
    CHECK(logged("window test.stable: click on rename \"Rename\" delivered"));
    CHECK(logged("window test.stable: text \"F\xC3\xA4nri\" in name delivered"));

    // not a widget that takes it, a disabled row, another opening, an unknown kind
    CHECK(svc->event(s.serial, EMF_UI_CLICK, ks("name"), ks("")) == KILN_ERR_NOT_FOUND);
    CHECK(svc->event(s.serial, KILN_EMF_WINDOW_EVENT_INPUT, ks("rename"), ks("x")) == KILN_ERR_NOT_FOUND);
    CHECK(svc->event(s.serial, EMF_UI_CLICK, ks("beast.Rex"), ks("")) == KILN_ERR_NOT_FOUND);
    CHECK(svc->event(s.serial + 1, EMF_UI_CLICK, ks("rename"), ks("")) == KILN_ERR_NOT_FOUND);
    CHECK(svc->event(s.serial, 9, ks("rename"), ks("")) == KILN_ERR_INVALID_ARGUMENT);
    f.step();
    CHECK(g_seen.size() == 2u);
    // an empty text is a text too: the script decides what it means
    CHECK(svc->event(s.serial, KILN_EMF_WINDOW_EVENT_INPUT, ks("name"), ks("")) == KILN_OK);
    f.step();
    REQUIRE(g_typed.size() == 2u);
    CHECK(g_typed[1].text.empty());

    // an update keeps the opening; the player's close is the mod's CLOSED by the player
    c.rows[0].text = "Fenrir";
    const uint32_t gen = svc->generation();
    REQUIRE(look_api()->update(&c.def, &c.more));
    CHECK(svc->generation() != gen);
    Shot again;
    CHECK(again.s.serial == s.serial);
    CHECK(again.str(again.items[0].text) == "Fenrir");
    CHECK(svc->event(s.serial, EMF_UI_CLOSED, ks(""), ks("")) == KILN_OK);
    f.step();
    REQUIRE(g_seen.size() == 3u);
    CHECK(g_seen[2].kind == EMF_UI_CLOSED);
    CHECK(g_seen[2].reason == EMF_UI_BY_PLAYER);
    CHECK(Shot().s.open == 0u);
    CHECK(svc->event(s.serial, EMF_UI_CLICK, ks("rename"), ks("")) == KILN_ERR_NOT_FOUND);
    g_typed.clear();
}

TEST_CASE("kiln.emf.window: without a claim, and when it runs out, the same window is drawn the plain way") {
    Fixture f;
    Card c;
    const KilnEmfWindowApi* svc = window_service();
    REQUIRE(look_api()->open(&c.def, &c.more));
    frame();
    CHECK(g_begins == 1);
    CHECK(g_capture == 1u);
    // the rows, then the detail rows, then the actions; a row's extra texts after its text; the text box is left out
    CHECK(g_drawn == std::vector<std::string>{"Fang (wolf, loyalty 3), at home [Active]", "Rex", "Fang", "Wolf, level 10", "Rename", "Call", "Release"});
    CHECK(logged("window test.stable: the text box name is not shown (the plain window has none)"));
    CHECK(Shot().s.open == 0u);  // not the consumer's
    g_click = "Rename";
    frame();
    g_click.clear();
    f.step();
    REQUIRE(g_seen.size() == 1u);
    CHECK(g_seen[0].key == "rename");

    svc->claim(1);  // Kiln.Ui comes up: the window is its from the next frame
    frame();
    CHECK(g_begins == 0);
    CHECK(g_capture == 0u);
    CHECK(Shot().s.open == 1u);
    // while Kiln.Ui holds the claim, kiln-emf does not steal Esc or close_key (Kiln.Ui owns keyboard routing)
    c.def.close_key = 'B';
    REQUIRE(look_api()->update(&c.def, &c.more));
    auto press = [](uint32_t vk) {
        KilnUiKey k{};
        k.vk = vk;
        k.down = 1;
        return g_key_fn(&k, nullptr);
    };
    CHECK_FALSE(press(0x1B));
    CHECK_FALSE(press('B'));
    CHECK(Shot().s.open == 1u);
    // renewing an active claim does not bump generation; reclaiming after expiry does
    const uint32_t gen_active = svc->generation();
    g_now += 1000;
    svc->claim(1);
    CHECK(svc->generation() == gen_active);
    g_now += KILN_EMF_WINDOW_CLAIM_MS + 1;  // claim runs out without a word
    frame();
    CHECK(g_begins == 1);
    CHECK(g_capture == 1u);
    CHECK(Shot().s.open == 0u);
    const uint32_t gen_expired = svc->generation();
    svc->claim(1);
    CHECK(svc->generation() != gen_expired);
    CHECK(Shot().s.open == 1u);
    svc->claim(0);
    // once unclaimed, kiln-emf's plain window handles close_key again
    CHECK(press('B'));
    f.step();
    REQUIRE(g_seen.size() == 2u);
    CHECK(g_seen[1].kind == EMF_UI_CLOSED);
    CHECK(g_seen[1].reason == EMF_UI_BY_PLAYER);
}

TEST_CASE("kiln.emf.window: a plain window is never the consumer's; a bad look definition is refused") {
    Fixture f;
    const KilnEmfWindowApi* svc = window_service();
    svc->claim(1);
    Def d;
    REQUIRE(f.table.window_open(&d.def));
    frame();
    CHECK(g_begins == 1);  // drawn by kiln-emf as ever
    CHECK(g_capture == 1u);
    CHECK(Shot().s.open == 0u);
    CHECK(f.table.window_close("test.stable"));
    f.step();
    g_lines.clear();
    {
        Card c;
        c.more.input = nullptr;
        CHECK_FALSE(look_api()->open(&c.def, &c.more));
        CHECK(logged("a text box without an input callback"));
    }
    {
        Card c;
        c.more.look = 7;
        CHECK_FALSE(look_api()->open(&c.def, &c.more));
        CHECK(logged("unknown look 7"));
    }
    {
        Card c;
        c.detail_more[2].max = 4;  // the button
        CHECK_FALSE(look_api()->open(&c.def, &c.more));
        CHECK(logged("detail widget 2: max is a text box's"));
    }
    {
        Card c;
        c.detail_more[1].max = 300;
        CHECK_FALSE(look_api()->open(&c.def, &c.more));
        CHECK(logged("detail widget 1: max must be 0 (the default) to 256 characters"));
    }
    {
        Card c;
        c.actions[1].type = EMF_UI_TEXT;
        CHECK_FALSE(look_api()->open(&c.def, &c.more));
        CHECK(logged("action 1: an action is a button with a key"));
    }
    {
        Card c;
        c.more.actions_count = 17;
        CHECK_FALSE(look_api()->open(&c.def, &c.more));
        CHECK(logged("at most 16 actions"));
    }
    {
        Card c;
        c.detail[2].type = 99;
        CHECK_FALSE(look_api()->open(&c.def, &c.more));
        CHECK(logged("detail widget 2: unknown type 99"));
    }
    CHECK_FALSE(look_api()->open(nullptr, nullptr));
    Card c;
    CHECK_FALSE(look_api()->open(&c.def, nullptr));
    CHECK(Shot().s.open == 0u);
    // a window opened plain cannot grow a text box by an update: it has no input callback
    REQUIRE(f.table.window_open(&d.def));
    CHECK_FALSE(look_api()->update(&d.def, &c.more));
    CHECK(f.table.window_close("test.stable"));
}
