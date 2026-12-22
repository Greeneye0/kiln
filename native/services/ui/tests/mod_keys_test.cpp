// SPDX-License-Identifier: MIT
// Real chat input subscription and frame publication. The host supplies two fake chat callers, empty
// input fields, and no history, completion, window sink or physical keys.
#include <cassert>
#include <cstdio>
#include <cstdlib>
#include <string_view>
#include <windows.h>
using DWORD = unsigned;
constexpr int VK_TAB = 9, VK_UP = 38, VK_DOWN = 40, VK_CONTROL = 17, VK_SHIFT = 16, VK_MENU = 18;
constexpr int MOVEFILE_REPLACE_EXISTING = 1, MOVEFILE_WRITE_THROUGH = 2;
int GetKeyState(int) { std::abort(); }
int MoveFileExW(const char*, const char*, int) { std::abort(); }
void DeleteFileW(const char*) { std::abort(); }
DWORD GetEnvironmentVariableA(std::string_view name, char* out, DWORD) {
    if (name != "KILN_CHAT_HISTORY" && name != "KILN_CHAT_COMPLETION") return 0;
    *out = '0';
    return 1;
}
#include "../chat_input_probe.cpp"
#include "../../../plugins/emf/src/mod_keys.h"

namespace kui {
KilnApi api{};
const KilnApi* g_api = &api;
KilnOwner g_owner = 7;
void logf(int, const char*, ...) {}
uint64_t now_ms() { return 0; }
void input_set_chat_sink(const ChatInputSink*) { std::abort(); }
void input_set_chat_pad(ChatPadFn) { std::abort(); }
void chat_log_sensitive(const chat_sensitive::Names&) {}
bool chat_offline_op(uint32_t) { return false; }
KilnResult chat_offline_io(KilnUiChatSearch*) { std::abort(); }
std::atomic<bool> g_menu_open{}, g_menu_fell_back{}, g_wheel_active{}, g_overlay_failed{}, g_text_input{};
std::atomic<uint32_t> g_interactive{};
bool page = false;
bool page_active() { return page; }
} // namespace kui

using namespace kui;
namespace gf = kiln::gate::functions;
static constexpr uintptr_t hud = 1, social = 2, other = 3;
static KilnGameFuncFn after;
static void* context;
static bool resolved = false;
static int state_reads = 0;

static void field(uintptr_t caller, bool focused, uint32_t event = 0) {
    StringHead empty{};
    struct { uint64_t padding; const StringHead* line; uint8_t editing; } widget{0, &empty, focused};
    KilnCallFrame frame{};
    frame.gpr[0] = reinterpret_cast<uintptr_t>(&widget);
    frame.gpr[1] = reinterpret_cast<uintptr_t>(&event);
    KilnGameFuncCall call{};
    call.frame = &frame;
    call.caller = caller;
    after(&call, context);
}

// Exercise the same UI table lookup and poll as a hosted EMF mod. Only USER32 is replaced here.
static void expect_poll(const KilnUiApi& ui, int vk, bool blocked, uint16_t physical = 0x8001) {
    assert(ui.mod_keys_blocked() == blocked);
    int reads = 0;
    const auto result = kemf::mod_key_state(&ui, vk, [&](int key) -> short {
        assert(key == vk);
        ++reads;
        return static_cast<short>(physical);
    });
    assert(reads == (blocked ? 0 : 1));
    assert(static_cast<uint16_t>(result) == (blocked ? 0 : physical));
}

int main() {
    api.feature = [](KilnStr n) { return resolved && std::string_view(n.ptr, n.len) == "chat.ui.input"; };
    api.symbol = [](KilnStr n, uintptr_t* out) -> KilnResult {
        *out = std::string_view(n.ptr, n.len) == "chatui/HudInputReturn" ? hud : social;
        return KILN_OK;
    };
    api.constant = [](KilnStr n, int64_t* out) -> KilnResult {
        *out = std::string_view(n.ptr, n.len) == "chatui/state.editing" ? 16 : 8;
        return KILN_OK;
    };
    KilnGateFunctionsApi gf_api{};
    gf_api.header = {sizeof gf_api, KILN_GATE_FUNCTIONS_VERSION};
    gf_api.state = [](uint32_t id) {
        return id == gf::chat::textInputProcess::kStableId || id == gf::chat::textInputState::kStableId
            ? KILN_GF_STATE_RESOLVED : KILN_GF_STATE_UNRESOLVED;
    };
    gf_api.subscribe = [](KilnOwner, const KilnGameFuncSubDesc* desc, KilnGameFuncFn fn, void* user,
                          KilnHandle* handle) -> KilnResult {
        assert(desc->func_id == gf::chat::textInputProcess::kStableId && desc->phase == KILN_GF_PHASE_AFTER);
        after = fn;
        context = user;
        *handle = 1;
        return KILN_OK;
    };
    gf_api.call = [](KilnOwner, uint32_t id, KilnCallFrame* frame) -> KilnResult {
        assert(id == gf::chat::textInputState::kStableId);
        ++state_reads;
        gf::detail::write_ret(frame, reinterpret_cast<void*>(frame->gpr[0]));
        return KILN_OK;
    };
    gf::bind(&gf_api);
    assert(!chat_input_probe_install() && !after);
    resolved = true;
    assert(chat_input_probe_install() && after);
    KilnUiApi ui{};
    ui.header = {sizeof ui, KILN_UI_VERSION};
    ui.mod_keys_blocked = &mod_keys_blocked;
    for (bool game_page : {false, true}) {
        g_menu_open = !game_page;
        page = game_page;
        // PageSettings.SearchField and TextBox share the same host. Focus can lag a frame
        // or drop between fields. The whole menu owns the keys throughout.
        expect_poll(ui, 'S', true);
        g_text_input = true;
        expect_poll(ui, 'S', true);          // search
        expect_poll(ui, 'S', true, 0x0001);  // released between polls
        g_text_input = false;
        expect_poll(ui, 'T', true);
        g_text_input = true;
        expect_poll(ui, 'T', true);          // text setting
        expect_poll(ui, 'T', true, 0x8000);
        g_menu_open = page = false;
        expect_poll(ui, 'T', false, 0x8000); // still held when the host closes
        expect_poll(ui, 'S', false, 0x0001); // a fresh gameplay tap before the next poll
        g_text_input = false;
    }
    g_interactive = 1;
    g_text_input = true;
    expect_poll(ui, 'S', false);  // the mod's own window and text field
    g_interactive = 0;
    g_text_input = false;
    g_menu_open = true;
    g_menu_fell_back = true;
    expect_poll(ui, 'S', false);  // only the fallback caption
    g_menu_fell_back = false;
    g_overlay_failed = true;
    expect_poll(ui, 'S', false);
    g_overlay_failed = g_menu_open = false;
    g_wheel_active = true;
    expect_poll(ui, 'W', true);
    g_wheel_active = false;
    expect_poll(ui, 'W', false);  // held past wheel close
    field(other, true);
    chat_input_frame_end(0);
    assert(!ui.mod_keys_blocked() && !state_reads);
    for (const auto caller : {hud, social}) {
        field(caller, true);
        field(caller == hud ? social : hud, false);
        chat_input_frame_end(0);
        expect_poll(ui, 'C', true);
        chat_input_frame_end(0);
        expect_poll(ui, 'C', false);
    }
    for (uint32_t event : {1u, 2u}) {
        field(hud, true);
        chat_input_frame_end(0);
        expect_poll(ui, 'C', true);
        field(hud, true, event);  // lingering edit byte on submit or dismissal, no history/completion
        chat_input_frame_end(0);
        expect_poll(ui, 'C', false);
    }
    field(social, true);
    chat_input_log_reset();  // the old world's last field must not rearm at frame end
    chat_input_frame_end(0);
    assert(!ui.mod_keys_blocked());
    g_overlay_failed = true;  // the game's chat is independent of overlay drawing
    field(hud, true);
    chat_input_frame_end(0);
    assert(ui.mod_keys_blocked());
    chat_input_log_reset();
    assert(!ui.mod_keys_blocked());

    // The normal completion path shares the same focus even without a rectangle or a draft.
    g_completion_on = true;
    for (uint32_t event : {1u, 2u}) {
        field(social, true);
        chat_input_frame_end(0);
        assert(ui.mod_keys_blocked() && !g_completion_snapshot.has_rect);
        field(social, true, event); // Enter or Escape, before the widget finishes closing
        chat_input_frame_end(0);
        assert(!ui.mod_keys_blocked());
    }
    field(hud, true);
    chat_input_frame_end(0);
    assert(ui.mod_keys_blocked());
    on_blur();
    assert(!ui.mod_keys_blocked());
    std::puts("EMF polls respect Kiln menu search and settings in both hosts, wheel, mod windows and native chat");
}
