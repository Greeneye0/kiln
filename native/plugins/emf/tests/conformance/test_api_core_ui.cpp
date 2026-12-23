// SPDX-License-Identifier: MIT
// EMF's main API file, the command, wheel, note and HUD cases, as conformance checks of kiln-emf (kiln#215).
//
// The cases and their names are EMF's (matenm and the EMF contributors, MIT; EMF 0.6.24 tests/test_api.cpp; the list of all
// its cases and where each went is in the header of test_api_core.cpp). There they run through EMF's core state, its
// command center, an overlay hook and its HUD list. Here the production commands.cpp (register_command, command_reply),
// api_wheel.cpp (wheel_open, with v26_model.cpp's copy of the definition) and api_game.cpp (notify, hud_set) are linked and the
// calls go through the slots fill_commands(), fill_wheel() and fill_game() wire. What stands in for EMF's console line is a
// line of <game>/emf/commands.txt under a temporary folder, taken by commands_poll_files() and run by
// commands_after_step(), the server world's next step; what stands in for EMF's overlay hook is a fake kiln.ui whose
// wheel_open records the wheel and answers (or refuses) as the case says, whose subscribe_frame keeps the frame callback
// (a case calls it, as kiln.ui does each frame) and whose draw_text records what a note or a HUD line draws.
//
// The kiln.emf.hud cases at the end (hud_service.h) are this file's own: the UTF-8 cut, the order of a snapshot, the generation
// and the claim of a consumer that draws the lines, through the table kemf::hud_service() returns.
//
// Holds these cases of EMF's test_api.cpp (names as in EMF), by their number in the list in test_api_core.cpp: 30, 47, 48,
// 49, 52 (the wheel_open half; the put_items_ex / take_items half is in test_api_core_items.cpp), 55 (6 of the 63), and 1
// case of this file's own (marked in its name). Nothing left out in this area.
//
// Every case runs in a child process (fork_child.h): commands.cpp, api_wheel.cpp and the HUD of api_game.cpp keep their
// registrations, the open wheel and the lines in module statics that have no reset. A check in a child is CK().
//
// A case tagged [differs] asserts what kiln-emf does where that is not what EMF does; the tag's text names the row in
// docs/kiln/emf-parity.md.
// `conformance_test_api_core_ui --test-case="*[differs*" --list-test-cases` lists them.
// Where only the log wording differs, the case asserts Kiln's wording.
#include <doctest.h>

#include <atomic>
#include <cstdarg>
#include <cstring>
#include <filesystem>
#include <fstream>
#include <functional>
#include <map>
#include <string>
#include <thread>
#include <vector>

#include "emf/emf.hpp"
#include "emf_internal.h"
#include "../../lua/src/lua_host/wheel_api.h"
#include "fork_child.h"
#include "hud_service.h"
#include "slow_parts.h"

namespace kemf {
const KilnApi* g_api = nullptr;
KilnOwner g_owner = 7;
uint32_t g_side = KILN_SIDE_CLIENT;
Services S;
Paths P;
thread_local Context t_ctx;
std::vector<std::unique_ptr<Mod>> g_mods;
std::mutex g_mods_mutex;
static Mod mod;
static std::vector<std::string> g_lines;
Mod* caller_mod(const void*) { return &mod; }
Mod* mod_of_address(const void*) { return &mod; }
Mod* find_mod(std::string_view) { return nullptr; }
const char* mod_name(const Mod*) { return "mod"; }
bool valid_mod_id(std::string_view) { return true; }
void unsupported(const Mod*, const char* fn, const char* why) { g_lines.push_back(std::string(fn) + " unsupported: " + (why ? why : "")); }
void refuse(const Mod*, const char* fn, const char* why, bool) { g_lines.push_back(std::string(fn) + " refused: " + why); }
void note_call(const char*) {}
void logf(int, const char* fmt, ...) {
    va_list ap;
    va_start(ap, fmt);
    g_lines.push_back(vformat(fmt, ap));
    va_end(ap);
}
void mod_logf(const Mod*, int, const char* fmt, ...) {
    va_list ap;
    va_start(ap, fmt);
    g_lines.push_back(vformat(fmt, ap));
    va_end(ap);
}
std::atomic<uint64_t> g_now{1000};  // now_ms(); the lease cases move it
uint64_t now_ms() { return g_now.load(std::memory_order_relaxed); }
uint64_t qpc_ns() { return 0; }
uint32_t server_session() { return 1; }
bool windows_want_frame() { return false; }
EmfWorld* world_of_kind(uint32_t kind) { return reinterpret_cast<EmfWorld*>(g_api->world(kind)); }
bool on_thread_of(EmfWorld* w) { return g_api->on_tick_thread() && w == world_of_kind(KILN_WORLD_SERVER); }
bool guarded(Mod*, const char*, ThunkFn fn, void* ctx) { return fn(ctx), true; }
uint32_t type_size(uint32_t) { return 0; }
std::wstring to_wide(std::string_view s) { return std::wstring(s.begin(), s.end()); }
std::string path_utf8(const std::filesystem::path& p) { return p.string(); }
void io_post(const char*, std::function<void()>) {}
bool write_file_atomic(const std::filesystem::path&, std::string_view) { return false; }
void players_world_loaded() {}
uint32_t spawn_pickup_for(Mod*, uint32_t, uint32_t, KilnVec3) { return 0; }
std::string settings_summary(const Mod*) { return {}; }
bool settings_set_text(const char*, const char*, const char*, std::string*) { return false; }
void fill_spawn(EmfApi*) {}
}  // namespace kemf
using namespace kemf;

namespace {

constexpr uint32_t kVkShift = 0x10, kVkLShift = 0xA0, kVkLButton = 0x01;
constexpr uint32_t kWheelV10Size = offsetof(EmfWheel, user) + sizeof(EmfWheel::user);  // 56

uint8_t g_server_obj[16], g_client_obj[16];
EmfWorld* ws() { return reinterpret_cast<EmfWorld*>(g_server_obj); }
EmfWorld* wc() { return reinterpret_cast<EmfWorld*>(g_client_obj); }
bool g_on_tick = true;
uintptr_t KILN_CALL k_world(uint32_t kind) {
    return kind == KILN_WORLD_SERVER ? reinterpret_cast<uintptr_t>(g_server_obj) : kind == KILN_WORLD_CLIENT ? reinterpret_cast<uintptr_t>(g_client_obj) : 0;
}
bool KILN_CALL k_on_tick_thread() { return g_on_tick; }
KilnApi g_kapi{};

// ------------------------------------------------------------------------------------------------- kiln.ui --------
struct UiWheel {
    bool open = false, accept = true;
    int opens = 0;
    KilnOwner owner = 0;
    std::string title;
    std::vector<std::string> items;
    uint32_t hold_key = 0;
    KilnUiWheelFn fn = nullptr;
    void* user = nullptr;
    int tree_opens = 0;            // through wheel_open_tree (kiln#407)
    std::vector<int32_t> parents;  // of the last one
    uint32_t item_size = 0;        // as given; kiln.ui refuses a wrong one
} g_wheel;
KilnResult KILN_CALL u_wheel_open(KilnOwner owner, const KilnUiWheel* w, KilnUiWheelFn fn, void* user, KilnHandle* out) {
    if (!g_wheel.accept || g_wheel.open) return KILN_ERR_UNAVAILABLE;  // the overlay cannot draw it, or one is open
    g_wheel.open = true;
    ++g_wheel.opens;
    g_wheel.owner = owner;
    g_wheel.title.assign(w->title.ptr, w->title.len);  // kiln.ui copies every string
    g_wheel.items.clear();
    for (uint32_t i = 0; i < w->count; ++i) g_wheel.items.emplace_back(w->items[i].ptr, w->items[i].len);
    g_wheel.hold_key = w->hold_key;
    g_wheel.fn = fn;
    g_wheel.user = user;
    *out = 1;
    return KILN_OK;
}
bool g_rings_shown = true;  // the player's switch
bool KILN_CALL u_wheel_rings_shown() { return g_rings_shown; }
KilnResult KILN_CALL u_wheel_open_tree(KilnOwner owner, const KilnUiWheelTree* w, KilnUiWheelFn fn, void* user, KilnHandle* out) {
    // as kiln.ui: how large an entry is, and the flags no version knows yet
    g_wheel.item_size = w->item_size;
    if (w->size < sizeof(KilnUiWheelTree) || w->item_size < sizeof(KilnUiWheelItem) || w->item_size % 8 || w->flags || w->reserved)
        return KILN_ERR_INVALID_ARGUMENT;
    for (uint32_t i = 0; i < w->count; ++i)
        if (w->items[i].flags) return KILN_ERR_INVALID_ARGUMENT;
    if (!g_wheel.accept || g_wheel.open) return KILN_ERR_UNAVAILABLE;
    g_wheel.open = true;
    ++g_wheel.tree_opens;
    g_wheel.owner = owner;
    g_wheel.title.assign(w->title.ptr, w->title.len);
    g_wheel.items.clear();
    g_wheel.parents.clear();
    for (uint32_t i = 0; i < w->count; ++i) {
        g_wheel.items.emplace_back(w->items[i].label.ptr, w->items[i].label.len);
        g_wheel.parents.push_back(w->items[i].parent);
    }
    g_wheel.hold_key = w->hold_key;
    g_wheel.fn = fn;
    g_wheel.user = user;
    *out = 1;
    return KILN_OK;
}
KilnResult KILN_CALL u_wheel_close(KilnHandle) {
    g_wheel.open = false;
    return KILN_OK;
}
bool KILN_CALL u_wheel_active() { return g_wheel.open; }
// the player picks (or cancels): kiln.ui closes the wheel and calls the function once, on the render thread
void wheel_ends(int32_t choice) {
    g_wheel.open = false;
    g_wheel.fn(choice, g_wheel.user);
}

KilnUiFrameFn g_frame_fn = nullptr;
uint32_t g_demand = 99;
struct Drawn {
    float x, y;
    std::string text;
};
std::vector<Drawn> g_drawn;
KilnResult KILN_CALL u_subscribe_frame(KilnOwner, KilnUiFrameFn fn, void*, KilnHandle* out) {
    g_frame_fn = fn;
    *out = 2;
    return KILN_OK;
}
void KILN_CALL u_set_demand(uint32_t layers) { g_demand = layers; }
void KILN_CALL u_draw_text(float x, float y, uint32_t, float, KilnStr text) { g_drawn.push_back({x, y, std::string(text.ptr, text.len)}); }
void KILN_CALL u_text_size(KilnStr text, float, float* w, float* h) {
    *w = 8.0f * static_cast<float>(text.len);
    *h = 16.0f;
}
KilnUiApi g_kui{};
// one overlay frame of a 1280 x 720 screen
void draw_frame() {
    g_drawn.clear();
    KilnUiFrame f{};
    f.size = sizeof f;
    f.width = 1280;
    f.height = 720;
    f.dpi_scale = 1;
    if (g_frame_fn) g_frame_fn(&f, nullptr);
}
bool drew(const std::string& text) {
    for (const auto& d : g_drawn)
        if (d.text == text) return true;
    return false;
}

bool logged(const std::string& needle) {
    for (const auto& l : g_lines)
        if (l.find(needle) != std::string::npos) return true;
    return false;
}

// ------------------------------------------------------------------------------------------------- commands ------
KilnChatReceiveFn g_receive = nullptr;
KilnResult KILN_CALL c_subscribe(KilnOwner, KilnChatReceiveFn fn, void*, KilnHandle* out) {
    g_receive = fn;
    *out = 1;
    return KILN_OK;
}
KilnResult KILN_CALL c_status(KilnChatStatus* out) {
    out->receive_hooked = 1;
    return KILN_OK;
}
KilnChatApi g_kchat{};
std::filesystem::path g_root;

struct Fixture {
    EmfApi table{};
    Fixture() {
        g_lines.clear();
        g_drawn.clear();
        g_wheel = {};
        g_frame_fn = nullptr;
        g_demand = 99;
        g_on_tick = true;
        g_side = KILN_SIDE_CLIENT;
        g_kapi = {};
        g_kapi.size = sizeof g_kapi;
        g_kapi.world = &k_world;
        g_kapi.on_tick_thread = &k_on_tick_thread;
        g_api = &g_kapi;
        g_kui = {};
        g_kui.header = {sizeof g_kui, KILN_UI_VERSION};
        g_kui.wheel_open = &u_wheel_open;
        g_kui.wheel_close = &u_wheel_close;
        g_kui.wheel_active = &u_wheel_active;
        g_kui.wheel_open_tree = &u_wheel_open_tree;
        g_kui.wheel_rings_shown = &u_wheel_rings_shown;
        g_kui.subscribe_frame = &u_subscribe_frame;
        g_kui.set_demand = &u_set_demand;
        g_kui.draw_text = &u_draw_text;
        g_kui.text_size = &u_text_size;
        S.ui = &g_kui;
        mod.id = "emf_tests";
        mod.owner = 42;
        table.size = sizeof table;
        table.version = EMF_API_VERSION;
        fill_game(&table);
        fill_wheel(&table);
        fill_commands(&table);
    }
    ~Fixture() {
        S.ui = nullptr;
        S.chat = nullptr;
        g_api = nullptr;
        emf::api_ref() = nullptr;
    }
};

std::vector<std::string> g_cmd_out;
void v6_cmd(EmfWorld*, int argc, const char* const* argv, void*) { emf::api()->command_reply("%s got %d args", argv[0], argc - 1); }

void wheel_cb(EmfWorld*, int, void*) {}
struct WheelResult {
    EmfWorld* world = nullptr;
    int choice = -99;
    void* user = nullptr;
    int calls = 0;
} g_wheel_cb;
void wheel_result_cb(EmfWorld* w, int choice, void* user) {
    g_wheel_cb.world = w;
    g_wheel_cb.choice = choice;
    g_wheel_cb.user = user;
    ++g_wheel_cb.calls;
}

}  // namespace

// ---- v6: commands ----
TEST_CASE("api v6: register_command adds a command that replies through command_reply [differs] (register_command (6): by design)") {
    // EMF refuses a second register_command of a name, even for the same function. kiln-emf takes the same function with the
    // same user value again as an update of the first (the help and flags are replaced) and answers true (commands.cpp, add).
    in_child("register_command", [](ChildChecks& ck) {
        Fixture f;
        g_root = std::filesystem::temp_directory_path() / ("kiln-emf-conformance-core-ui-" + std::to_string(getpid()));
        std::filesystem::remove_all(g_root);
        std::filesystem::create_directories(g_root);
        P.config = P.emf = g_root;
        g_kchat = {};
        g_kchat.header = {sizeof g_kchat, KILN_CHAT_VERSION};
        g_kchat.subscribe = &c_subscribe;
        g_kchat.status = &c_status;
        S.chat = &g_kchat;
        emf::api_ref() = &f.table;
        commands_on_ready();
        const EmfApi* api = &f.table;
        CK(api->version >= 6);
        if (!api->register_command || !api->command_reply) {
            CK(false);
            return;
        }
        CK(api->register_command("mymod.hello", ": say hello", v6_cmd, nullptr));
        g_lines.clear();
        CK(api->register_command("MyMod.Hello", "", v6_cmd, nullptr));  // EMF: false, a duplicate
        CK(!api->register_command("MyMod.Hello", "", [](EmfWorld*, int, const char* const*, void*) {}, nullptr));  // another function: refused
        CK(logged("register_command refused: the command MyMod.Hello exists already"));
        CK(!api->register_command(nullptr, "", v6_cmd, nullptr));
        CK(!api->register_command("mymod.nocb", "", nullptr, nullptr));
        CK(!api->register_command("help", "", v6_cmd, nullptr));  // a built-in
        // a console line: emf/commands.txt, taken while the server world steps, run in the next step
        std::ofstream(P.emf / "commands.txt") << "mymod.hello a b\n";
        commands_server_pre();
        commands_poll_files();
        commands_after_step(ws(), EMF_WORLD_SERVER);
        CK(logged("[cmd] mymod.hello got 2 args"));
        const size_t before = g_lines.size();
        api->command_reply("outside %d", 1);  // no command running: dropped, no crash
        CK(g_lines.size() == before);
        std::error_code ec;
        std::filesystem::remove_all(g_root, ec);
    });
}

// ---- v10: radial wheel and notify ----
TEST_CASE("api v10: wheel_open validates, copies the entries and asks the overlay [differs] (wheel_open (10): by design)") {
    // EMF refuses a definition whose items array has a NULL label ("ok", NULL). kiln-emf takes a NULL label as an empty one
    // (v26_model.cpp, copy_wheel_def: "a NULL label is empty") and opens the wheel. Another difference that is kiln-emf's
    // own: it refuses a wheel while one is open (its own record of the one wheel kiln.ui allows), where EMF's overlay hook
    // decides; the cases end each wheel before the next.
    in_child("wheel_open", [](ChildChecks& ck) {
        Fixture f;
        const EmfApi* api = &f.table;
        CK(api->version >= 10);
        if (!api->wheel_open) {
            CK(false);
            return;
        }
        std::string a = "Mace", b = "Shield";
        const char* items[] = {a.c_str(), b.c_str()};
        int user = 0;
        EmfWheel w{};
        w.size = sizeof(EmfWheel);
        w.title = "Villager 1025";
        w.items = items;
        w.count = 2;
        w.hold_key = 0x4A;
        w.world_kind = EMF_WORLD_SERVER;
        w.cb = wheel_cb;
        w.user = &user;
        CK(api->wheel_open(&w));
        a = "changed after the call";  // the core keeps its own copy
        CK(g_wheel.opens == 1);
        CK(g_wheel.title == "Villager 1025");
        CK((g_wheel.items == std::vector<std::string>{"Mace", "Shield"}));
        CK(g_wheel.hold_key == 0x4A);
        CK(g_wheel.owner == 7);  // kiln-emf's own owner, by design: kiln.ui has one global wheel, owned by the plugin
        // a wheel is open: another one is refused (kiln.ui allows one)
        CK(!api->wheel_open(&w));
        CK(logged("wheel_open refused: another wheel is open"));
        wheel_ends(-1);  // the player cancels
        g_wheel.accept = false;  // the overlay refuses (the console or another wheel is open)
        CK(!api->wheel_open(&w));
        g_wheel.accept = true;
        g_lines.clear();
        EmfWheel bad = w;
        bad.count = 0;
        CK(!api->wheel_open(&bad));
        bad = w;
        bad.count = 65;
        CK(!api->wheel_open(&bad));
        bad = w;
        bad.cb = nullptr;
        CK(!api->wheel_open(&bad));
        bad = w;
        bad.world_kind = EMF_WORLD_PREDICTION;
        CK(!api->wheel_open(&bad));
        bad = w;
        bad.size = 8;
        CK(!api->wheel_open(&bad));
        CK(!api->wheel_open(nullptr));
        CK(logged("wheel_open refused"));
        CK(g_wheel.opens == 1);  // none of the bad ones reached the overlay
        bad = w;
        bad.hold_key = kVkLButton;  // a mouse button's release never reaches the wheel as a key
        CK(!api->wheel_open(&bad));
        bad.hold_key = kVkLShift;  // raw input reports the generic VK_SHIFT, never VK_LSHIFT
        CK(!api->wheel_open(&bad));
        CK(logged("a keyboard key's generic virtual-key code"));
        bad.hold_key = kVkShift;
        CK(api->wheel_open(&bad));
        CK(g_wheel.opens == 2);
        wheel_ends(0);
        // a NULL label
        const char* holes[] = {"ok", nullptr};
        bad = w;
        bad.items = holes;
        CK(api->wheel_open(&bad));  // EMF: false
        CK((g_wheel.items == std::vector<std::string>{"ok", ""}));
        wheel_ends(-1);
        S.ui = nullptr;  // no overlay
        CK(!api->wheel_open(&w));
        CK(logged("wheel_open refused: the in-game overlay is off"));
    });
}

TEST_CASE("api v10: wheel_open is refused on a dedicated server (this file's own case)") {
    in_child("wheel server", [](ChildChecks& ck) {
        Fixture f;
        g_side = KILN_SIDE_SERVER;
        const char* items[] = {"a"};
        EmfWheel w{};
        w.size = sizeof(EmfWheel);
        w.items = items;
        w.count = 1;
        w.world_kind = EMF_WORLD_SERVER;
        w.cb = wheel_cb;
        CK(!f.table.wheel_open(&w));
        CK(logged("wheel_open refused: a dedicated server has no overlay"));
        CK(g_wheel.opens == 0);
    });
}

TEST_CASE("api v10: the wheel's choice reaches the mod after the next step of the world kind it asked for") {
    in_child("wheel choice", [](ChildChecks& ck) {
        Fixture f;
        const char* items[] = {"a", "b", "c", "d"};
        int user = 0;
        EmfWheel w{};
        w.size = sizeof(EmfWheel);
        w.items = items;
        w.count = 4;
        w.world_kind = EMF_WORLD_SERVER;
        w.cb = wheel_result_cb;
        w.user = &user;
        g_wheel_cb = {};
        CK(f.table.wheel_open(&w));
        wheel_ends(3);  // the player picks the fourth; kiln.ui calls on the render thread
        CK(g_wheel_cb.calls == 0);  // not before the step
        wheel_after_step(wc(), EMF_WORLD_CLIENT);  // another world kind's step: not its callback
        CK(g_wheel_cb.calls == 0);
        wheel_after_step(ws(), EMF_WORLD_SERVER);
        CK(g_wheel_cb.calls == 1);
        CK(g_wheel_cb.choice == 3);
        CK(g_wheel_cb.world == ws());
        CK(g_wheel_cb.user == &user);
        wheel_after_step(ws(), EMF_WORLD_SERVER);
        CK(g_wheel_cb.calls == 1);  // once
    });
}

TEST_CASE("the wheel with sub-entries (the Lua host's private table, not EmfApi): parents reach kiln.ui's wheel_open_tree; bad trees and an older kiln.ui are refused (this file's own case)") {
    in_child("wheel tree", [](ChildChecks& ck) {
        Fixture f;
        const auto* t = static_cast<const emf::lua::WheelTreeApi*>(wheel_tree_api());
        CK(t && t->size == sizeof *t && t->version == 1);
        CK(t->rings() == 3);
        // the player's switch (the second result of emf.wheel_rings()): kiln.ui's wheel_rings_shown as it is now; a
        // kiln.ui whose table ends before it draws the rings always
        CK(t->shown());
        g_rings_shown = false;
        CK(!t->shown() && t->rings() == 3);
        g_kui.header.size = offsetof(KilnUiApi, wheel_rings_shown);
        CK(t->shown());
        g_kui.header.size = sizeof(KilnUiApi);
        g_rings_shown = true;
        const char* items[] = {"Pets", "Wolf", "Call", "Tame"};
        const int32_t parents[] = {-1, 0, 1, -1};
        int user = 0;
        EmfWheel w{};
        w.size = sizeof(EmfWheel);
        w.title = "Summons";
        w.items = items;
        w.count = 4;
        w.hold_key = 0x47;
        w.world_kind = EMF_WORLD_CLIENT;
        w.cb = wheel_result_cb;
        w.user = &user;
        g_wheel_cb = {};
        CK(t->open(&w, parents));
        CK(g_wheel.tree_opens == 1);
        CK(g_wheel.item_size == sizeof(KilnUiWheelItem));
        CK(g_wheel.opens == 0);
        CK(g_wheel.title == "Summons");
        CK((g_wheel.items == std::vector<std::string>{"Pets", "Wolf", "Call", "Tame"}));
        CK((g_wheel.parents == std::vector<int32_t>{-1, 0, 1, -1}));
        CK(g_wheel.hold_key == 0x47);
        wheel_ends(2);  // Pets / Wolf / Call: the entry's index, as wheel_open's choice
        wheel_after_step(wc(), EMF_WORLD_CLIENT);
        CK(g_wheel_cb.calls == 1);
        CK(g_wheel_cb.choice == 2);
        CK(g_wheel_cb.user == &user);
        // every entry in the first ring: EMF's own wheel, through wheel_open
        const int32_t flat[] = {-1, -1, -1, -1};
        CK(t->open(&w, flat));
        CK(g_wheel.tree_opens == 1);
        CK(g_wheel.opens == 1);
        wheel_ends(-1);
        // refused: no parents, a parent that is not an earlier entry, a fourth ring, more than 256 entries
        g_lines.clear();
        CK(!t->open(&w, nullptr));
        CK(logged("parents is NULL"));
        const int32_t later[] = {-1, 2, 0, -1};
        CK(!t->open(&w, later));
        CK(logged("entry 1: its parent must be -1 or an earlier entry"));
        const int32_t deep[] = {-1, 0, 1, 2};
        CK(!t->open(&w, deep));
        CK(logged("would be in a fourth ring"));
        std::vector<const char*> many(257, "x");
        std::vector<int32_t> many_parents(257, -1);
        EmfWheel big = w;
        big.items = many.data();
        big.count = 257;
        CK(!t->open(&big, many_parents.data()));
        CK(logged("a wheel has 1 to 256 entries"));
        big.count = 256;  // more than wheel_open's 64, in one ring: still EMF's wheel
        CK(t->open(&big, many_parents.data()));
        CK(g_wheel.opens == 2);
        wheel_ends(-1);
        CK(g_wheel.tree_opens == 1);  // none of the bad ones reached the overlay
        // a kiln.ui whose table ends before wheel_open_tree: one ring, and sub-entries are refused
        g_kui.header.size = offsetof(KilnUiApi, wheel_open_tree);
        CK(t->rings() == 1);
        CK(!t->shown());  // one ring: no outer rings to show
        CK(!t->open(&w, parents));
        CK(logged("this kiln.ui has no wheel with sub-entries"));
        CK(t->open(&w, flat));
        wheel_ends(-1);
        // where no wheel can open, entries with sub-entries are still fine to write: a script that runs on both sides (or
        // while the overlay is off) must not stop at them. Only the opening is refused, as wheel_open's.
        g_kui.header.size = sizeof(KilnUiApi);
        S.ui = nullptr;
        CK(t->rings() == 3);
        CK(t->shown());  // no kiln.ui, no switch: the entries' shape
        CK(!t->open(&w, parents));
        S.ui = &g_kui;
        g_side = KILN_SIDE_SERVER;
        CK(t->rings() == 3);
        CK(!t->open(&w, parents));
        CK(logged("a dedicated server has no overlay"));
        CK(g_wheel.tree_opens == 1);
    });
}

TEST_CASE("api v10: notify formats the line and hands it to the overlay (and the log)") {
    in_child("notify", [](ChildChecks& ck) {
        Fixture f;
        f.table.notify("villager %u is waiting for %s", 1025u, "wood");
        CK(logged("[note] villager 1025 is waiting for wood"));
        draw_frame();  // the overlay draws the note
        CK(drew("villager 1025 is waiting for wood"));
        CK(g_demand == 1);  // kiln.ui is asked for frames while a note is up
        S.ui = nullptr;
        g_lines.clear();
        f.table.notify("no overlay: %d", 7);
        CK(logged("no overlay: 7"));
    });
}

TEST_CASE("api sizes: wheel_open (v10) and put_items_ex / take_items (v11) take their version's size; less is refused") {
    // this binary holds the wheel_open half; the put_items_ex and take_items half is in test_api_core_items.cpp
    in_child("wheel sizes", [](ChildChecks& ck) {
        Fixture f;
        const char* items[] = {"a"};
        EmfWheel w{};
        w.size = kWheelV10Size;
        w.items = items;
        w.count = 1;
        w.world_kind = EMF_WORLD_SERVER;
        w.cb = wheel_cb;
        CK(f.table.wheel_open(&w));
        wheel_ends(-1);
        w.size = kWheelV10Size - 1;
        CK(!f.table.wheel_open(&w));
        CK(g_wheel.opens == 1);
    });
}

TEST_CASE("api v12: hud_set keeps a line on screen by id; bad input is refused") {
    in_child("hud_set", [](ChildChecks& ck) {
        Fixture f;
        const EmfApi* api = &f.table;
        CK(api->version >= 12);
        if (!api->hud_set) {
            CK(false);
            return;
        }
        CK(api->hud_set("clock.time", "14:05", EMF_HUD_TOP_RIGHT, 0));
        draw_frame();
        CK(drew("14:05"));
        CK(g_drawn.size() == 1);
        CK(api->hud_set("clock.time", "14:06", EMF_HUD_TOP_RIGHT, 0));  // the same id: the line is replaced
        draw_frame();
        CK(!drew("14:05") && drew("14:06"));
        CK(api->hud_set("clock.time", nullptr, EMF_HUD_TOP_RIGHT, 0));  // null text removes it
        draw_frame();
        CK(g_drawn.empty());
        CK(g_demand == 0);  // no line, no note: no frames needed
        g_lines.clear();
        CK(!api->hud_set("bad id", "x", EMF_HUD_TOP_RIGHT, 0));
        CK(!api->hud_set("ok.id", "x", 7, 0));
        CK(!api->hud_set(nullptr, "x", 0, 0));
        CK(logged("hud_set refused"));
    });
}

// ---- kiln.emf.hud v1 (hud_service.h; kiln-emf's own: the table has no counterpart in EMF) ----
namespace {
std::vector<KilnEmfHudLine> hud_lines(const KilnEmfHudApi* h, uint32_t* generation = nullptr) {
    std::vector<KilnEmfHudLine> v(KILN_EMF_HUD_MAX_LINES);
    uint32_t n = 99;
    const KilnResult rc = h->snapshot(v.data(), static_cast<uint32_t>(v.size()), &n, generation);
    if (rc != KILN_OK) n = 0;
    v.resize(n);
    return v;
}
std::string id_of(const KilnEmfHudLine& l) { return std::string(l.id, l.id_len); }
std::string text_of(const KilnEmfHudLine& l) { return std::string(l.text, l.text_len); }
}  // namespace

TEST_CASE("kiln.emf.hud: the table's header, and the lines come out by place, then by the id's bytes") {
    in_child("hud_service order", [](ChildChecks& ck) {
        Fixture f;
        const KilnEmfHudApi* h = hud_service();
        CK(h->header.size == sizeof(KilnEmfHudApi) && h->header.version == KILN_EMF_HUD_VERSION);
        CK(h->generation() == 0);
        CK(hud_lines(h).empty());
        // capacity 0 with no lines succeeds without touching out
        uint32_t empty_n = 77, empty_gen = 77;
        CK(h->snapshot(nullptr, 0, &empty_n, &empty_gen) == KILN_OK && empty_n == 0 && empty_gen == 0);
        const EmfApi* api = &f.table;
        CK(api->hud_set("b", "bottom right b", EMF_HUD_BOTTOM_RIGHT, 0x11223344u));
        CK(api->hud_set("z", "top z", EMF_HUD_TOP_RIGHT, 0));
        CK(api->hud_set("a", "left a", EMF_HUD_BOTTOM_LEFT, 0));
        CK(api->hud_set("B", "top B", EMF_HUD_TOP_RIGHT, 0xFF0000FFu));
        CK(api->hud_set("a1", "bottom right a1", EMF_HUD_BOTTOM_RIGHT, 0));
        uint32_t gen = 0;
        const auto v = hud_lines(h, &gen);
        CK(v.size() == 5);
        CK(gen == h->generation() && gen == 5);
        if (v.size() == 5) {
            // top right: "B" (0x42) before "z" (0x7A); bottom right: "a1" before "b"; then bottom left
            CK(id_of(v[0]) == "B" && v[0].place == 0 && v[0].rgba == 0xFF0000FFu && text_of(v[0]) == "top B");
            CK(id_of(v[1]) == "z" && v[1].place == 0 && v[1].rgba == 0);
            CK(id_of(v[2]) == "a1" && v[2].place == 1);
            CK(id_of(v[3]) == "b" && v[3].place == 1 && v[3].rgba == 0x11223344u);
            CK(id_of(v[4]) == "a" && v[4].place == 2 && text_of(v[4]) == "left a");
        }
    });
}

TEST_CASE("kiln.emf.hud: the text is cut at 160 bytes without ending inside a character") {
    in_child("hud_service cut", [](ChildChecks& ck) {
        Fixture f;
        const EmfApi* api = &f.table;
        const KilnEmfHudApi* h = hud_service();
        // 160 ASCII bytes and more: cut at 160
        CK(api->hud_set("ascii", std::string(200, 'x').c_str(), EMF_HUD_TOP_RIGHT, 0));
        // 159 bytes, then a 2-byte character (bytes 160 and 161): the character would end past the cut, so it goes whole
        const std::string two = std::string(159, 'x') + "\xC3\xA9" + "tail";
        CK(api->hud_set("two", two.c_str(), EMF_HUD_TOP_RIGHT, 0));
        // 157 bytes, then a 3-byte character (157..159): it fits
        const std::string three = std::string(157, 'y') + "\xE2\x82\xAC" + "tail";
        CK(api->hud_set("three", three.c_str(), EMF_HUD_TOP_RIGHT, 0));
        // 156 bytes, then a 4-byte character (156..159): it fits
        const std::string four = std::string(156, 'z') + "\xF0\x9F\x98\x80" + "tail";
        CK(api->hud_set("four", four.c_str(), EMF_HUD_TOP_RIGHT, 0));
        // 158 bytes, then a 4-byte character (158..161): it would be cut after two of its bytes, so it goes whole
        const std::string split = std::string(158, 'w') + "\xF0\x9F\x98\x80";
        CK(api->hud_set("split", split.c_str(), EMF_HUD_TOP_RIGHT, 0));
        // a text of 160 bytes or fewer is kept as it is
        CK(api->hud_set("exact", std::string(160, 'e').c_str(), EMF_HUD_TOP_RIGHT, 0));
        const auto v = hud_lines(h);
        CK(v.size() == 6);
        for (const auto& l : v) {
            const std::string id = id_of(l), t = text_of(l);
            CK(t.size() <= 160);
            if (id == "ascii") CK(t == std::string(160, 'x'));
            if (id == "two") CK(t == std::string(159, 'x'));
            if (id == "three") CK(t == std::string(157, 'y') + "\xE2\x82\xAC");
            if (id == "four") CK(t == std::string(156, 'z') + "\xF0\x9F\x98\x80");
            if (id == "split") CK(t == std::string(158, 'w'));
            if (id == "exact") CK(t.size() == 160);
        }
    });
}

TEST_CASE("kiln.emf.hud: the generation moves only when a line changes; 32 lines at most; empty text removes") {
    in_child("hud_service generation", [](ChildChecks& ck) {
        Fixture f;
        const EmfApi* api = &f.table;
        const KilnEmfHudApi* h = hud_service();
        CK(h->generation() == 0);
        CK(api->hud_set("a", "one", EMF_HUD_TOP_RIGHT, 0));
        CK(h->generation() == 1);
        CK(api->hud_set("a", "one", EMF_HUD_TOP_RIGHT, 0));  // nothing changed
        CK(h->generation() == 1);
        CK(api->hud_set("a", "two", EMF_HUD_TOP_RIGHT, 0));
        CK(h->generation() == 2);
        CK(api->hud_set("a", "two", EMF_HUD_TOP_RIGHT, 5));  // the colour
        CK(h->generation() == 3);
        CK(api->hud_set("a", "two", EMF_HUD_BOTTOM_LEFT, 5));  // the place
        CK(h->generation() == 4);
        CK(api->hud_set("gone", "", EMF_HUD_TOP_RIGHT, 0));  // removing what is not there
        CK(h->generation() == 4);
        CK(api->hud_set("a", "", EMF_HUD_TOP_RIGHT, 0));
        CK(h->generation() == 5);
        CK(hud_lines(h).empty());
        for (int i = 0; i < 32; ++i) CK(api->hud_set(("n" + std::to_string(i)).c_str(), "x", EMF_HUD_TOP_RIGHT, 0));
        const uint32_t full = h->generation();
        CK(!api->hud_set("n32", "x", EMF_HUD_TOP_RIGHT, 0));  // refused: the 33rd
        CK(h->generation() == full);
        CK(api->hud_set("n0", "y", EMF_HUD_TOP_RIGHT, 0));  // an existing id still changes
        CK(h->generation() == full + 1);
        CK(hud_lines(h).size() == 32);
        // a buffer that is too small: the count, no copy
        KilnEmfHudLine one[1];
        std::memset(one, 0x7F, sizeof one);
        uint32_t n = 0;
        CK(h->snapshot(one, 1, &n, nullptr) == KILN_ERR_BUFFER_TOO_SMALL && n == 32 && one[0].place == 0x7F7F7F7Fu);
        CK(h->snapshot(one, 1, nullptr, nullptr) == KILN_ERR_INVALID_ARGUMENT);
        CK(h->snapshot(nullptr, 1, &n, nullptr) == KILN_ERR_INVALID_ARGUMENT);
        CK(h->snapshot(nullptr, 0, &n, nullptr) == KILN_ERR_BUFFER_TOO_SMALL && n == 32);
    });
}

TEST_CASE("kiln.emf.hud: kiln-emf draws the lines until a consumer claims them, and again when the claim runs out or is given up") {
    in_child("hud_service claim", [](ChildChecks& ck) {
        Fixture f;
        const EmfApi* api = &f.table;
        const KilnEmfHudApi* h = hud_service();
        g_now = 1000;
        CK(api->hud_set("a", "line a", EMF_HUD_TOP_RIGHT, 0));
        draw_frame();
        CK(drew("line a"));  // no consumer: as before
        h->claim(1);
        draw_frame();
        CK(!drew("line a"));
        CK(api->hud_set("a", "line a2", EMF_HUD_TOP_RIGHT, 0));
        api->notify("a note");
        draw_frame();
        CK(!drew("line a2") && drew("a note"));  // the notes stay kiln-emf's
        CK(g_demand == 1);                       // frames still come: the claim can run out
        g_now = 1000 + KILN_EMF_HUD_CLAIM_MS;    // the last moment the claim holds
        draw_frame();
        CK(!drew("line a2"));
        h->claim(1);  // renewed from here
        g_now = 1000 + KILN_EMF_HUD_CLAIM_MS + 4000;
        draw_frame();
        CK(!drew("line a2"));
        g_now = 1000 + KILN_EMF_HUD_CLAIM_MS + KILN_EMF_HUD_CLAIM_MS + 1;  // not renewed: it ran out
        draw_frame();
        CK(drew("line a2"));
        h->claim(1);
        draw_frame();
        CK(!drew("line a2"));
        h->claim(0);  // given up
        draw_frame();
        CK(drew("line a2"));
        g_now = 1000;
    });
}

TEST_CASE("kiln.emf.hud: concurrent hud_set, generation, snapshot, claim and hud_frame are race-free and hand back cleanly") {
    in_child("hud_service threads", [](ChildChecks& ck) {
        Fixture f;
        const EmfApi* api = &f.table;
        const KilnEmfHudApi* h = hud_service();
        g_now.store(5000, std::memory_order_relaxed);
        CK(api->hud_set("seed", "init", EMF_HUD_TOP_RIGHT, 0));  // installs g_frame_fn before threads start
        std::atomic<bool> stop{false};
        std::atomic<bool> bad{false};

        std::thread writer([&] {
            for (int i = 0; i < 400; ++i) {
                const std::string id = "t" + std::to_string(i % 12);
                const std::string text = (i % 5 == 0) ? "" : ("val-" + std::to_string(i));
                const uint32_t place = static_cast<uint32_t>(i % 3);
                const uint32_t rgba = (i % 2 == 0) ? 0u : 0x112233FFu;
                if (!api->hud_set(id.c_str(), text.c_str(), place, rgba)) bad.store(true, std::memory_order_relaxed);
            }
            stop.store(true, std::memory_order_release);
        });

        std::thread consumer([&] {
            uint32_t last_gen = 0;
            KilnEmfHudLine buf[KILN_EMF_HUD_MAX_LINES];
            int step = 0;
            while (!stop.load(std::memory_order_acquire) || step < 50) {
                const uint32_t g = h->generation();
                if (g < last_gen) bad.store(true, std::memory_order_relaxed);
                uint32_t n = 0, snap_gen = 0;
                const KilnResult rc = h->snapshot(buf, KILN_EMF_HUD_MAX_LINES, &n, &snap_gen);
                if (rc != KILN_OK || n > KILN_EMF_HUD_MAX_LINES || snap_gen < g) bad.store(true, std::memory_order_relaxed);
                for (uint32_t i = 0; i < n; ++i) {
                    if (buf[i].place > EMF_HUD_BOTTOM_LEFT || buf[i].id_len == 0 || buf[i].id_len > KILN_EMF_HUD_ID_MAX ||
                        buf[i].text_len > KILN_EMF_HUD_TEXT_MAX)
                        bad.store(true, std::memory_order_relaxed);
                    if (i > 0) {
                        const bool order_ok = buf[i - 1].place < buf[i].place ||
                                              (buf[i - 1].place == buf[i].place && id_of(buf[i - 1]) < id_of(buf[i]));
                        if (!order_ok) bad.store(true, std::memory_order_relaxed);
                    }
                }
                last_gen = snap_gen;
                h->claim((step % 3 == 0) ? 0u : 1u);
                ++step;
            }
        });

        std::thread renderer([&] {
            int frames = 0;
            while (!stop.load(std::memory_order_acquire) || frames < 50) {
                g_now.fetch_add(10, std::memory_order_relaxed);
                draw_frame();
                ++frames;
            }
        });

        writer.join();
        consumer.join();
        renderer.join();
        CK(!bad.load(std::memory_order_relaxed));

        // Clean hand-back after concurrent churn: release claim and verify kiln-emf draws the current lines.
        h->claim(0);
        CK(api->hud_set("after", "back to emf", EMF_HUD_BOTTOM_LEFT, 0));
        draw_frame();
        CK(drew("back to emf"));
        h->claim(1);
        draw_frame();
        CK(!drew("back to emf"));
        h->claim(0);
        draw_frame();
        CK(drew("back to emf"));
    });
}
