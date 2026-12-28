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
// under a temporary folder, the production decoder and a fake kiln.ui that collects the RGBA uploads.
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
// The world-started hook resets window events. Pictures resets the image table and the shutdown flag between cases.
#include <doctest.h>

#include <unistd.h>

#include <cstdarg>
#include <algorithm>
#include <cstdio>
#include <cstring>
#include <deque>
#include <filesystem>
#include <fstream>
#include <functional>
#include <map>
#include <set>
#include <string>
#include <thread>
#include <utility>
#include <vector>

#include "emf_internal.h"
#include "services/kiln_ui.h"
#include "services/kiln_markers.h"
#include "v26_model.h"
#include "window_service.h"
#include "../../lua/src/lua_host/window_api.h"
#include "png_decode.h"

// Compare to the unmodified decoder used by kiln.ui image_load (style.cpp).
#define STB_IMAGE_STATIC
#define STB_IMAGE_IMPLEMENTATION
#define STBI_ONLY_PNG
#define STBI_NO_STDIO
#pragma GCC diagnostic push
#pragma GCC diagnostic ignored "-Wunused-function"
#include "stb/stb_image.h"
#pragma GCC diagnostic pop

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
// the clock and the disk thread of the picture cases (#498): time moves when a case says so, a job runs when it says so
static uint64_t g_now = 1000;
uint64_t now_ms() { return g_now; }
static std::deque<std::function<void()>> g_io;
static bool g_threaded = true;
bool io_threaded() { return g_threaded; }
void io_post(const char*, std::function<void()> job) {
    if (g_threaded) g_io.push_back(std::move(job));
    else job();
}
static void run_io() {
    while (!g_io.empty()) {
        auto job = std::move(g_io.front());
        g_io.pop_front();
        job();
    }
}
#ifdef KEMF_WINDOWS_TEST
bool windows_test_ui_available();
uint64_t windows_test_bytes();
void windows_test_forget_images();              // api_windows.cpp: every picture forgotten, its frames freed
size_t windows_test_frames(uint32_t handle);    // how many frames a handle holds now (no side effects)
#endif
static thread_local Mod* g_caller = &mod;
Mod* caller_mod(const void*) { return g_caller; }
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
static std::string g_drawing;
static bool g_finish_early = false;
static void (*g_when_drawn)();
bool portraits_wait(const std::string& key) { return key != g_drawing; }
bool portraits_drawing(const std::string& key) { return key == g_drawing; }
void portraits_when_drawn(void (*fn)()) {
    if (g_finish_early) g_drawing.clear();  // worker finished before seeing this callback
    g_when_drawn = fn;
}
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
std::vector<uint32_t> g_loaded;  // the width of each picture kiln-emf handed to kiln.ui (image_load_rgba)
KilnHandle g_next_image = 100;
std::set<KilnHandle> g_live;      // kiln.ui's pictures of kiln-emf, not freed
std::vector<KilnHandle> g_freed;  // freed ones, in order
std::vector<KilnHandle> g_shown;  // the pictures kiln.ui drew in the last frame
std::function<void()> g_on_upload;
size_t g_fail_at = SIZE_MAX;
size_t g_room = SIZE_MAX;         // how many pictures kiln.ui takes (960 for all mods in the game)
int g_linger = 0;                 // a freed picture keeps its place for this many more image_load_rgba calls
std::vector<int> g_dying;         // the places freed pictures still keep

std::string str(KilnStr s) { return std::string(s.ptr ? s.ptr : "", s.ptr ? s.len : 0); }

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
    g_ui.image = [](KilnHandle h, float, float) { g_shown.push_back(h); };
    g_ui.image_button = [](KilnStr, KilnHandle h, float, float) {
        g_shown.push_back(h);
        return false;
    };
    g_ui.image_free = [](KilnHandle h) {
        CHECK(g_live.erase(h) == 1);
        g_freed.push_back(h);
        if (g_linger) g_dying.push_back(g_linger);
    };
    // kiln-emf decodes PNGs itself (#498) and hands kiln.ui the pixels: a 0 can only mean that kiln.ui has no room
    g_ui.image_load = [](KilnOwner, const void*, size_t) -> KilnHandle { return 0; };
    g_ui.image_load_rgba = [](KilnOwner, const uint8_t* rgba, uint32_t w, uint32_t h) -> KilnHandle {
        if (auto action = std::exchange(g_on_upload, {})) action();
        if (g_loaded.size() == g_fail_at) throw std::bad_alloc();
        for (int& d : g_dying) --d;
        g_dying.erase(std::remove_if(g_dying.begin(), g_dying.end(), [](int d) { return d <= 0; }), g_dying.end());
        if (!rgba || !w || !h || g_live.size() + g_dying.size() >= g_room) return 0;
        g_loaded.push_back(w);
        g_live.insert(g_next_image);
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
    static uint64_t frames = 0;
    fr.frame = ++frames;
    g_drawn.clear();
    g_shown.clear();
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

// a real PNG of the given size (RGBA, 8 bits, deflate without compression), every pixel the same: kiln-emf decodes it
std::string png(uint32_t width, uint32_t height, std::string raw = {}, uint8_t depth = 8, uint8_t color = 6,
                bool interlaced = false) {
    static const auto table = [] {
        std::vector<uint32_t> t(256);
        for (uint32_t n = 0; n < 256; ++n) {
            uint32_t c = n;
            for (int k = 0; k < 8; ++k) c = (c & 1) ? 0xEDB88320u ^ (c >> 1) : c >> 1;
            t[n] = c;
        }
        return t;
    }();
    auto crc = [](const std::string& s) {
        uint32_t c = 0xFFFFFFFFu;
        for (unsigned char b : s) c = table[(c ^ b) & 0xFF] ^ (c >> 8);
        return c ^ 0xFFFFFFFFu;
    };
    auto be = [](std::string& s, uint32_t v) {
        for (int shift = 24; shift >= 0; shift -= 8) s.push_back(static_cast<char>((v >> shift) & 0xFF));
    };
    if (raw.empty()) for (uint32_t y = 0; y < height; ++y) {
        raw.push_back('\0');  // no filter
        for (uint32_t x = 0; x < width; ++x) raw.append("\x80\x40\x20\xff", 4);
    }
    std::string z("\x78\x01", 2);
    for (size_t at = 0;;) {
        const size_t n = std::min<size_t>(65535, raw.size() - at);
        const bool last = at + n == raw.size();
        z.push_back(last ? 1 : 0);
        z.push_back(static_cast<char>(n & 0xFF));
        z.push_back(static_cast<char>(n >> 8));
        z.push_back(static_cast<char>(~n & 0xFF));
        z.push_back(static_cast<char>((~n >> 8) & 0xFF));
        z.append(raw, at, n);
        at += n;
        if (last) break;
    }
    uint32_t a = 1, b = 0;
    for (unsigned char c : raw) {
        a = (a + c) % 65521;
        b = (b + a) % 65521;
    }
    be(z, (b << 16) | a);
    auto chunk = [&](std::string& out, const char* type, const std::string& data) {
        be(out, static_cast<uint32_t>(data.size()));
        const std::string typed = std::string(type, 4) + data;
        out += typed;
        be(out, crc(typed));
    };
    std::string out("\x89PNG\r\n\x1a\n", 8), ihdr;
    be(ihdr, width);
    be(ihdr, height);
    ihdr.push_back(static_cast<char>(depth));
    ihdr.push_back(static_cast<char>(color));
    ihdr.append(2, 0);
    ihdr.push_back(interlaced ? 1 : 0);
    chunk(out, "IHDR", ihdr);
    if (color == 3) {
        chunk(out, "PLTE", std::string("\xff\x11\x22\x33\x44\x55", 6));
        chunk(out, "tRNS", std::string("\0\x80", 2));
    }
    chunk(out, "IDAT", z);
    chunk(out, "IEND", "");
    return out;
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

#ifdef KEMF_WINDOWS_TEST
namespace {
// #498: a case's own pictures, from no picture at all (the list of earlier cases forgotten) and kiln.ui's fake reset
struct Pictures {
    std::filesystem::path root;
    explicit Pictures(const char* name) {
        windows_test_forget_images();
        g_loaded.clear();
        g_freed.clear();
        g_dying.clear();
        g_live.clear();
        g_room = SIZE_MAX;
        g_linger = 0;
        g_io.clear();
        g_now = 1000;
        root = P.emf / name;
        P.emf = root;
    }
    void add(const std::string& name, const std::string& bytes) const { write(root / "mods" / name, bytes); }
};
// a window that shows `icon` (an EMF_UI_IMAGE widget)
struct Shows {
    EmfUiWidget widget{};
    EmfWindowDef def{};
    explicit Shows(uint32_t icon) {
        widget.type = EMF_UI_IMAGE;
        widget.icon = icon;
        def.size = sizeof def;
        def.id = "test.pictures";
        def.title = "Pictures";
        def.widgets = &widget;
        def.count = 1;
        def.widget_size = sizeof(EmfUiWidget);
        def.world_kind = EMF_WORLD_SERVER;
        def.cb = record;
    }
};
bool has_frames(uint32_t handle) { return windows_test_frames(handle) != 0; }
}  // namespace

namespace {
// Use the real marker adapter and its retry path. The store holds a borrowed native handle until a successful edit.
KilnMarkersApi store{};
std::map<std::string, KilnHandle> icons;
bool reject_edit = false;
void marker_store(Fixture& f) {
    markers_shutdown();
    icons.clear();
    reject_edit = false;
    mod.owner = 18;
    f.api.service = [](KilnStr name, uint32_t) -> const void* { return str(name) == KILN_MARKERS_SERVICE ? &store : nullptr; };
    store.header = {sizeof store, KILN_MARKERS_VERSION};
    store.bind_owner = [](KilnOwner, KilnStr) -> KilnResult { return KILN_OK; };
    store.release_owner = [](KilnOwner) -> KilnResult { icons.clear(); return KILN_OK; };
    store.subscribe = [](KilnOwner, KilnMarkerChangedFn, KilnMarkerVisibilityFn, KilnMarkerCatalogFn, void*, KilnHandle*) -> KilnResult {
        return KILN_ERR_UNAVAILABLE;
    };
    store.set_local_ex = [](KilnOwner, const KilnMarkerSpecEx* s, KilnMarkerResult* r) -> KilnResult {
        if (reject_edit) return KILN_ERR_INVALID_ARGUMENT;
        icons[str(s->base.key)] = s->image;
        r->committed = 1;
        return KILN_OK;
    };
    store.send_ex = [](KilnOwner, KilnEntity, const KilnMarkerSpecEx*, KilnMarkerResult*) -> KilnResult { return KILN_ERR_UNAVAILABLE; };
    store.remove_local = [](KilnOwner, KilnStr k, KilnMarkerResult* r) -> KilnResult {
        if (reject_edit) return KILN_ERR_UNAVAILABLE;
        icons.erase(str(k));
        r->committed = 1;
        return KILN_OK;
    };
    store.clear_local = [](KilnOwner, KilnMarkerResult* r) -> KilnResult {
        icons.clear();
        r->committed = 1;
        return KILN_OK;
    };
    fill_markers(&f.table);
}
EmfMarker pin(const char* id, uint32_t icon) {
    EmfMarker m{};
    m.size = sizeof m;
    m.id = id;
    m.flags = EMF_MARKER_WORLD;
    m.icon = icon;
    return m;
}
}  // namespace

TEST_CASE("image_load: changing one marker through 59 pictures for 200 rounds returns its previous loans") {
    Fixture f;
    Pictures pics("marker-cycle");
    marker_store(f);
    // Two complete pictures and one spare slot. Every miss exercises a partial upload and its rollback.
    g_room = 5;
    for (int i = 0; i < 59; ++i)
        for (auto name : {"/a.png", "/b.png"}) pics.add(std::to_string(i) + name, png(8, 8));
    for (int round = 0; round < 200; ++round) {
        for (uint32_t i = 0; i < 59; ++i) {
            const auto h = f.table.image_load(std::to_string(i).c_str());
            REQUIRE(h == i + 1);
            auto m = pin("one", h);
            REQUIRE(f.table.marker_set(&m));
            for (int tries = 0; !icons["one"] && tries < 3; ++tries) {
                g_now += 100;
                markers_after_step(nullptr, EMF_WORLD_CLIENT);
                run_io();
                markers_after_step(nullptr, EMF_WORLD_CLIENT);
            }
            REQUIRE(g_live.count(icons["one"]) == 1);
            REQUIRE(windows_test_frames(h) == 2);
            REQUIRE(windows_test_bytes() == g_live.size() * 8 * 8 * 4);
            REQUIRE(g_loaded.size() == g_live.size() + g_freed.size());
        }
    }
    CHECK(f.table.marker_clear() == 1);
    markers_shutdown();
    windows_test_forget_images();
    CHECK(g_loaded.size() == g_freed.size());
}

TEST_CASE("image_load: shared marker icons survive failed edits and leave after the last borrower") {
    Fixture f;
    Pictures pics("shared-icon");
    marker_store(f);
    g_room = 2;
    for (auto name : {"a", "b", "c", "d"}) pics.add(name, png(8, 8));
    const auto a = f.table.image_load("a");
    auto first = pin("first", a), second = pin("second", a);
    REQUIRE(f.table.marker_set(&first));
    REQUIRE(f.table.marker_set(&second));
    const auto borrowed = icons["second"];
    REQUIRE(f.table.marker_remove("first"));
    second.icon = f.table.image_load("b");
    reject_edit = true;
    CHECK_FALSE(f.table.marker_set(&second));
    CHECK_FALSE(f.table.marker_remove("second"));
    reject_edit = false;
    const auto c = f.table.image_load("c");
    CHECK(g_live.count(borrowed) == 1);
    CHECK_FALSE(has_frames(second.icon));
    REQUIRE(f.table.marker_clear() == 1);
    g_now += 100;
    KilnHandle canvas = 0;
    REQUIRE(image_native(c, &canvas));
    run_io();
    REQUIRE(image_native(c, &canvas));
    REQUIRE(canvas != 0);
    CHECK(f.table.image_load("d") != 0);
    CHECK_FALSE(has_frames(a));
    CHECK(g_live.count(canvas) == 1);
    markers_shutdown();
}

TEST_CASE("image_load: making room for bytes also counts the slots still retiring in kiln.ui") {
    Fixture f;
    Pictures pics("two-limits");
    const std::string big = png(512, 512);
    for (int i = 0; i < 64; ++i) pics.add(std::to_string(i), big);
    g_room = 64;
    for (int i = 0; i < 64; ++i) REQUIRE(f.table.image_load(std::to_string(i).c_str()) != 0);
    g_linger = 2;
    pics.add("extra", big);
    const auto extra = f.table.image_load("extra");
    REQUIRE(extra != 0);
    CHECK(g_freed.size() == 1);
    CHECK(windows_test_bytes() == 63ull * 1024 * 1024);
    Shows w(extra);
    REQUIRE(f.table.window_open(&w.def));
    g_now += 100;
    frame();
    run_io();
    CHECK(has_frames(extra));
    CHECK(g_live.size() == 64);
    CHECK(windows_test_bytes() == v26::kMaxImageBytes);
}

TEST_CASE("image_load: another mod and an overfull window cannot displace a continuously drawn picture") {
    Fixture f;
    Pictures pics("two-mods");
    pics.add("a", png(8, 8));
    pics.add("b", png(8, 8));
    g_room = 1;
    const auto first = f.table.image_load("a");
    REQUIRE(first != 0);
    const auto shown = *g_live.begin();
    Shows w(first);
    REQUIRE(f.table.window_open(&w.def));
    frame();
    CHECK(g_shown == std::vector<KilnHandle>{shown});
    Mod other;
    g_caller = &other;
    const auto second = f.table.image_load("b");
    g_caller = &mod;
    REQUIRE(second != 0);
    Def both("test.pictures");
    both.widgets[0] = both.widgets[1] = w.widget;
    both.widgets[1].icon = second;
    REQUIRE(f.table.window_update(&both.def));
    size_t jobs = 0;
    for (int i = 0; i < 400; ++i) {
        g_now += 10;
        frame();
        CHECK(g_shown == std::vector<KilnHandle>{shown});
        jobs += g_io.size();
        run_io();
    }
    CHECK(jobs == v26::kImageGiveUpMs / v26::kImageRetryMs);
    CHECK(g_freed.empty());
    CHECK(windows_test_bytes() == 8 * 8 * 4);
}

TEST_CASE("image_load: losing a race with portrait completion queues the decode outside the caller") {
    Fixture f;
    Pictures pics("early");
    write(P.emf / "cache/portraits/early/0.png", png(8, 8));
    g_drawing = "early";
    g_finish_early = true;
    const auto handle = f.table.image_load("portrait:early");
    g_finish_early = false;
    REQUIRE(handle != 0);
    CHECK(g_loaded.empty());
    CHECK(g_io.size() == 1);
    run_io();
    CHECK(windows_test_frames(handle) == 1);
}

TEST_CASE("image_load: a marker waiting for a portrait keeps its frame through the next marker step") {
    Fixture f;
    Pictures pics("pending");
    marker_store(f);
    write(P.emf / "cache/portraits/pending/0.png", png(8, 8));
    pics.add("other", png(8, 8));
    g_room = 1;
    g_drawing = "pending";
    const auto handle = f.table.image_load("portrait:pending");
    auto m = pin("waiting", handle);
    REQUIRE(f.table.marker_set(&m));
    CHECK(icons["waiting"] == 0);
    g_drawing.clear();
    REQUIRE(g_when_drawn);
    g_when_drawn();
    REQUIRE(has_frames(handle));
    const auto first = *g_live.begin();
    CHECK(f.table.image_load("other") != 0);
    markers_after_step(nullptr, EMF_WORLD_CLIENT);
    CHECK(icons["waiting"] == first);
    CHECK(g_live.count(first) == 1);
    markers_shutdown();
}

TEST_CASE("image_load: shutdown drains frame and key callbacks without holding their subscription mutex") {
    Fixture f;
    Pictures pics("drain");
    Def d;
    REQUIRE(f.table.window_open(&d.def));
    static int drained;
    drained = 0;
    const auto previous = g_ui.unsubscribe;
    g_ui.unsubscribe = [](KilnHandle) -> KilnResult {
        // A frame callback closing a window can reenter window_open (ensure_ui) while unsubscribe waits for it.
        std::thread callback([] { if (windows_test_ui_available()) ++drained; });
        callback.join();
        return KILN_OK;
    };
    windows_shutdown();
    g_ui.unsubscribe = previous;
    CHECK(drained == 2);
    windows_test_forget_images();
}

TEST_CASE("image_load: overlapping calls for one path reserve and upload just once") {
    Fixture f;
    Pictures pics("overlap");
    pics.add("same", png(8, 8));
    pics.add("other", png(8, 8));
    uint32_t same = 0, other = 0;
    g_on_upload = [&] {
        std::thread second([&] {
            same = f.table.image_load("same");
            other = f.table.image_load("other");
        });
        second.join();
    };
    const auto first = f.table.image_load("same");
    REQUIRE(first != 0);
    CHECK(same == first);
    CHECK(other != 0);
    CHECK(other != first);
    CHECK(g_loaded.size() == 2);
    CHECK(g_freed.empty());
    CHECK(windows_test_bytes() == 2 * 8 * 8 * 4);
}

TEST_CASE("image_load: a disk upload interrupted by shutdown stops and returns every frame once") {
    Fixture f;
    Pictures pics("shutdown");
    pics.add("three/a.png", png(8, 8));
    pics.add("three/b.png", png(8, 8));
    pics.add("three/c.png", png(8, 8));
    g_room = 0;
    const auto h = f.table.image_load("three");
    g_room = 3;
    g_now += 100;
    KilnHandle out;
    REQUIRE(image_native(h, &out));
    REQUIRE(g_io.size() == 1);
    g_on_upload = [] { windows_shutdown(); };
    run_io();
    CHECK(g_loaded.size() <= 1);
    CHECK(g_live.empty());
    CHECK(g_loaded.size() == g_freed.size());
    CHECK(windows_test_bytes() == 0);
    CHECK_FALSE(image_native(h, &out));
    windows_test_forget_images();
}

TEST_CASE("image_load: decode each frame before reading the next and keep the whole picture or nothing") {
    Fixture f;
    Pictures pics("bad-folder");
    pics.add("frames/a.png", png(8, 8).substr(0, 43));  // truncated after the header
    pics.add("frames/b.png", png(8, 9));
    CHECK(f.table.image_load("frames") == 0);
    CHECK(logged("a.png could not be decoded"));
    CHECK(g_loaded.empty());
    CHECK(windows_test_bytes() == 0);
}

TEST_CASE("image_load: RGBA matches kiln.ui's PNG decoder on grey, 16-bit, transparent palette and Adam7") {
    const std::vector<std::string> samples = {
        png(2, 1, std::string("\0\x13\x85", 3), 8, 0),
        png(1, 1, std::string("\0\x12\x34\x56\x78\x9a\xbc\xde\xf0", 9), 16, 6),
        png(2, 1, std::string("\0\0\1", 3), 8, 3),
        png(2, 2, std::string("\0\x11\0\x22\0\x33\x44", 7), 8, 0, true)
    };
    for (const auto& s : samples) {
        const auto* data = reinterpret_cast<const uint8_t*>(s.data());
        int x, y, channels;
        std::unique_ptr<stbi_uc, decltype(&stbi_image_free)> ref(
            stbi_load_from_memory(data, static_cast<int>(s.size()), &x, &y, &channels, 4), &stbi_image_free);
        REQUIRE(ref != nullptr);
        std::vector<uint8_t> pixels;
        uint32_t w, h;
        REQUIRE(png_rgba(data, s.size(), 512, &pixels, &w, &h));
        CHECK(w == static_cast<uint32_t>(x));
        CHECK(h == static_cast<uint32_t>(y));
        REQUIRE(pixels.size() == w * h * 4);
        CHECK(std::memcmp(pixels.data(), ref.get(), pixels.size()) == 0);
    }
}

TEST_CASE("image_load: malformed sizes, missing RGBA slot, and all 64 frames of a 512 square picture") {
    Fixture f;
    Pictures pics("maximum");
    std::string bad = png(8, 8);
    bad[16] = 1;  // IHDR claims over 16 million pixels across
    pics.add("wide.png", bad);
    CHECK(f.table.image_load("wide.png") == 0);
    CHECK(logged("larger than 512"));
    bad = png(8, 8);
    bad[19] = 9;  // the scanlines do not contain the promised pixels
    pics.add("short.png", bad);
    CHECK(f.table.image_load("short.png") == 0);
    CHECK(logged("short.png could not be decoded"));
    KilnUiApi old = g_ui;
    old.header.size = offsetof(KilnUiApi, image_load_rgba);
    S.ui = &old;
    CHECK(f.table.image_load("full") == 0);
    CHECK(logged("no image_load_rgba"));
    S.ui = &g_ui;
    CHECK(g_loaded.empty());
    const auto big = png(512, 512);
    for (int i = 0; i < 64; ++i) pics.add("full/" + std::to_string(i) + ".png", big);
    const auto handle = f.table.image_load("full");
    CHECK(windows_test_frames(handle) == 64);
    CHECK(windows_test_bytes() == v26::kMaxImageBytes);
    CHECK(g_live.size() == 64);
}

TEST_CASE("image_load: an exception on a later frame returns the reservation and earlier frames") {
    Fixture f;
    Pictures pics("upload-rollback");
    pics.add("two/a.png", png(16, 16));
    pics.add("two/b.png", png(16, 16));
    g_fail_at = 1;
    CHECK_NOTHROW(f.table.image_load("two"));
    g_fail_at = SIZE_MAX;
    CHECK(g_live.empty());
    CHECK(windows_test_bytes() == 0);
}

TEST_CASE("kiln.emf.window: a picture Kiln.Ui draws is not let go, and one that was let go loads again when it asks") {
    Fixture f;
    Pictures pics("consumer");
    pics.add("a", png(8, 8));
    pics.add("b", png(8, 8));
    g_room = 1;
    const auto first = f.table.image_load("a");
    REQUIRE(first != 0);
    const KilnHandle its = *g_live.begin();
    const KilnEmfWindowApi* svc = window_service();
    KilnHandle got = 0;
    uint32_t w = 0, h = 0;
    const auto ask = [&](uint32_t icon) {
        got = 0;
        return svc->image(icon, 0, &got, &w, &h);
    };
    CHECK(ask(first) == 1u);
    CHECK(got == its);
    // another picture wants the only place while the first is on the screen
    const auto second = f.table.image_load("b");
    REQUIRE(second != 0);
    for (int i = 0; i < 40; ++i) {
        g_now += 100;
        frame();
        CHECK(ask(first) == 1u);
        CHECK(got == its);
        ask(second);
        run_io();
    }
    CHECK(g_freed.empty());
    CHECK_FALSE(has_frames(second));
    // the first is off the screen: the second gets its place, only because Kiln.Ui asks for it
    REQUIRE(f.table.image_load("b") == second);
    for (int i = 0; i < 40 && !has_frames(second); ++i) {
        g_now += v26::kImageIdleMs;
        frame();
        ask(second);
        run_io();
    }
    CHECK(g_freed == std::vector<KilnHandle>{its});
    CHECK(ask(second) == 1u);
    CHECK(got != 0);
    CHECK(w == 8u);
    // and back: asked for again it loads on the disk thread, never inside the call
    g_now += 2 * v26::kImageIdleMs;
    CHECK(ask(first) == 0u);
    CHECK(got == 0);
    CHECK_FALSE(has_frames(first));
    REQUIRE(g_io.size() == 1u);
    for (int i = 0; i < 40 && !has_frames(first); ++i) {
        run_io();
        g_now += v26::kImageIdleMs;
        ask(first);
    }
    CHECK(has_frames(first));
}

TEST_CASE("image_load: without a disk thread there is no eviction or decode during a draw") {
    Fixture f;
    Pictures pics("no-worker");
    pics.add("first", png(8, 8));
    pics.add("second", png(8, 8));
    g_room = 1;
    g_threaded = false;
    const auto a = f.table.image_load("first");
    const auto b = f.table.image_load("second");
    CHECK(b == 0);
    CHECK(has_frames(a));
    Shows w(a);
    REQUIRE(f.table.window_open(&w.def));
    g_now += 100;
    frame();
    CHECK(g_shown.size() == 1);
    CHECK(g_freed.empty());
    g_threaded = true;
}

TEST_CASE("image_load [kiln#498]: past the 64 MB the picture used longest ago is let go, its handle stays and loads again when drawn, extra case") {
    Fixture f;
    Pictures pics("case-release-bytes");
    const std::string big = png(512, 512);  // 1 MiB of pixels: 64 fill the 64 MB
    std::vector<uint32_t> h;
    for (int i = 0; i <= 64; ++i) pics.add("p" + std::to_string(i) + ".png", big);
    for (int i = 0; i < 64; ++i) {
        h.push_back(f.table.image_load(("p" + std::to_string(i) + ".png").c_str()));
        REQUIRE(h.back() != 0u);
        g_now += 1;
    }
    CHECK(g_freed.empty());
    CHECK(g_live.size() == 64u);
    const KilnHandle first = *g_live.begin();
    // the 65th: today "the 64 MB for pictures are used up"; now the one used longest ago (p0) makes room
    g_lines.clear();
    const uint32_t extra = f.table.image_load("p64.png");
    CHECK(extra != 0u);
    CHECK(g_freed == std::vector<KilnHandle>{first});
    CHECK_FALSE(logged("refused"));
    CHECK(f.table.image_load("p0.png") == h[0]);  // the same handle: a let-go picture keeps it
    CHECK_FALSE(has_frames(h[0]));
    // drawn: it draws nothing this frame and loads again on kiln-emf's own thread (never during the frame), making room by
    // letting go of the next one used longest ago (p1)
    Shows w(h[0]);
    REQUIRE(f.table.window_open(&w.def));
    frame();
    CHECK(g_shown.empty());
    CHECK(g_freed.size() == 1u);  // nothing loaded or let go while the frame was drawn
    REQUIRE(g_io.size() == 1u);
    run_io();
    CHECK(has_frames(h[0]));
    CHECK(g_freed.size() == 2u);
    CHECK_FALSE(has_frames(h[1]));
    frame();
    CHECK(g_shown.size() == 1u);  // drawn again
    CHECK(f.table.window_close("test.pictures"));
}

TEST_CASE("image_load [kiln#498]: kept are pictures lent to a marker or canvas and those an open window shows; with nothing left to let go, refused as before, extra case") {
    Fixture f;
    Pictures pics("case-release-kept");
    const std::string big = png(512, 512);
    std::vector<uint32_t> h;
    for (int i = 0; i <= 66; ++i) pics.add("p" + std::to_string(i) + ".png", big);
    for (int i = 0; i < 64; ++i) {
        h.push_back(f.table.image_load(("p" + std::to_string(i) + ".png").c_str()));
        REQUIRE(h.back() != 0u);
        g_now += 1;
    }
    KilnHandle lent = 0;
    REQUIRE(image_native(h[0], &lent));  // a map marker holds p0's first frame
    REQUIRE(lent != 0u);
    Shows w(h[1]);
    REQUIRE(f.table.window_open(&w.def));
    frame();  // p1 is on the screen
    CHECK(g_shown.size() == 1u);
    h.push_back(f.table.image_load("p64.png"));
    CHECK(h.back() != 0u);
    CHECK(has_frames(h[0]));
    CHECK(has_frames(h[1]));
    CHECK_FALSE(has_frames(h[2]));  // the oldest that may go
    // two seconds and 30 frames later p1 is no longer on the screen (the window shows something else): it may go too
    CHECK(f.table.window_close("test.pictures"));
    g_now += 2000;
    for (int i = 3; i < 64; ++i) image_native(h[i], &lent);  // every other picture but p64 is lent
    h.push_back(f.table.image_load("p65.png"));
    CHECK(h.back() != 0u);
    CHECK_FALSE(has_frames(h[1]));  // p1 went first: used before p64 was loaded
    CHECK(has_frames(h[64]));
    image_native(h[64], &lent);
    image_native(h[65], &lent);
    // now nothing may go: refused with the message of before, no handle
    g_lines.clear();
    CHECK(f.table.image_load("p66.png") == 0u);
    CHECK(logged("the 64 MB for pictures are used up"));
}

TEST_CASE("image_load [kiln#498]: kiln.ui full: pictures are let go by count and the new one loads a little later; a broken PNG is named before anything goes, extra case") {
    Fixture f;
    Pictures pics("case-release-room");
    for (const char* n : {"a", "b", "c", "d"}) pics.add(std::string(n) + ".png", png(8, 8));
    std::string broken = png(8, 8);
    broken[41] = '\xff';  // the zlib header of its pixels: not a stream
    broken[42] = '\xff';
    pics.add("broken.png", broken);
    g_room = 3;
    const uint32_t a = f.table.image_load("a.png");
    g_now += 1;
    const uint32_t b = f.table.image_load("b.png");
    g_now += 1;
    const uint32_t c = f.table.image_load("c.png");
    REQUIRE((a && b && c));
    // a broken PNG: named as such, and nothing is let go for it
    g_lines.clear();
    CHECK(f.table.image_load("broken.png") == 0u);
    CHECK(logged("could not be decoded"));
    CHECK(g_freed.empty());
    // kiln.ui is full, and a freed picture keeps its place for a moment: the oldest (a) is let go, the new one gets its
    // handle at once and loads when it is drawn, a little later
    g_linger = 2;
    g_lines.clear();
    const uint32_t d = f.table.image_load("d.png");
    CHECK(d != 0u);
    CHECK_FALSE(logged("refused"));
    CHECK(g_freed.size() == 1u);
    CHECK_FALSE(has_frames(a));
    CHECK_FALSE(has_frames(d));
    Shows w(d);
    REQUIRE(f.table.window_open(&w.def));
    for (int i = 0; i < 5 && !has_frames(d); ++i) {  // a few frames, 100 ms apart
        g_now += 100;
        frame();
        run_io();
    }
    CHECK(has_frames(d));
    frame();
    CHECK(g_shown.size() == 1u);
    CHECK(f.table.window_close("test.pictures"));
}

TEST_CASE("image_load [kiln#498]: a let-go picture with no room in the 64 MB is not read again until others may go, and said once, extra case") {
    Fixture f;
    Pictures pics("case-release-held");
    const std::string big = png(512, 512);
    std::vector<uint32_t> h;
    for (int i = 0; i <= 64; ++i) pics.add("p" + std::to_string(i) + ".png", big);
    for (int i = 0; i <= 64; ++i) {  // the 65th lets go of p0
        h.push_back(f.table.image_load(("p" + std::to_string(i) + ".png").c_str()));
        REQUIRE(h.back() != 0u);
        g_now += 1;
    }
    REQUIRE_FALSE(has_frames(h[0]));
    KilnHandle lent = 0;
    for (int i = 1; i <= 64; ++i) image_native(h[i], &lent);  // every other picture is on a map marker
    Shows w(h[0]);
    REQUIRE(f.table.window_open(&w.def));
    g_lines.clear();
    const size_t uploads = g_loaded.size();
    frame();
    run_io();
    CHECK_FALSE(has_frames(h[0]));
    CHECK(g_loaded.size() == uploads);  // nothing handed to kiln.ui
    for (int i = 0; i < 10; ++i) {  // drawn for another second: not tried again
        g_now += 100;
        frame();
        CHECK(g_io.empty());
    }
    g_now += 1000;  // two seconds later it is tried again
    frame();
    CHECK(g_io.size() == 1u);
    run_io();
    int said = 0;
    for (const auto& l : g_lines) said += l.text.find("64 MB") != std::string::npos;
    CHECK(said == 1);
    CHECK(f.table.window_close("test.pictures"));
}

TEST_CASE("image_load [kiln#498]: kiln.ui stays full: tried again for a few seconds, then said once, extra case") {
    Fixture f;
    Pictures pics("case-release-never");
    for (const char* n : {"a", "b"}) pics.add(std::string(n) + ".png", png(8, 8));
    g_room = 1;
    const uint32_t a = f.table.image_load("a.png");
    REQUIRE(a != 0u);
    g_linger = 1000000;  // a freed picture never gives its place back (another mod holds the rest, say)
    const uint32_t b = f.table.image_load("b.png");
    REQUIRE(b != 0u);
    Shows w(b);
    REQUIRE(f.table.window_open(&w.def));
    g_lines.clear();
    for (int i = 0; i < 100; ++i) {  // five seconds of frames, 50 ms apart
        g_now += 50;
        frame();
        run_io();
    }
    CHECK_FALSE(has_frames(b));
    int said = 0;
    for (const auto& l : g_lines) said += l.text.find("no room") != std::string::npos;
    CHECK(said == 1);
    CHECK(f.table.window_close("test.pictures"));
}
#endif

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
