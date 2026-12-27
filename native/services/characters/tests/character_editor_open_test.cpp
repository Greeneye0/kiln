// SPDX-License-Identifier: MIT
// The actual UI-frame bridge, with a fake GameUiData, client session, reflection and Gate. No game or Windows calls.
#include <windows.h>
#include <cassert>
#include <string_view>

#define __try try
#define __except(x) catch (...)
#include "../character_editor.cpp"

namespace {
using namespace kiln::chareditor;

struct Play { uint8_t hud = 1; } play;
struct State { uint8_t page = KILN_UI_STATE_PLAY; Play* current = &play; } state;
struct Data { State* active = &state; } data;
struct App { Data* ui = &data; } app, other;
App* published = &app;
KilnSessionInfo session{};
KilnTypesApi types{};
KilnUiApi ui{};
KilnGateFunctionsApi gate{};
KilnGameTapFn tap = nullptr;
void* user = nullptr;
KilnGameFuncDestroyFn destroy = nullptr;
int installed = 0, calls = 0;
bool fault = false, nested = false;
uint64_t returned = 1;

void insert() {
    KilnRegisters regs{};
    tap(&regs, 0, user);
}

void after() {
    KilnCallFrame frame{};
    KilnGameFuncCall call{};
    call.frame = &frame;
    gf::ui::gameUiFrame::AfterEvent ev(&call);
    hk_game_ui_frame_after(ev);
}

KilnApi setup() {
    session.worlds[KILN_WORLD_CLIENT] = 1;
    session.sessions[KILN_WORLD_CLIENT] = 3;
    types.header = {sizeof types, KILN_TYPES_VERSION};
    types.type_by_name = [](KilnStr) { return reinterpret_cast<const KilnType*>(&types); };
    types.type_info = [](const KilnType*, KilnTypeInfo* out) -> KilnResult {
        out->kind = KILN_TYPE_ENUM;
        out->field_count = 3;
        return KILN_OK;
    };
    types.type_enum = [](const KilnType*, uint32_t index, KilnStr* name, int64_t* value) -> KilnResult {
        const char* names[] = {"InGame", "NoUi", "CharacterCustomization"};
        const int numbers[] = {1, 51, 46};
        *name = ks(names[index]);
        *value = numbers[index];
        return KILN_OK;
    };
    ui.header = {sizeof ui, 1};
    ui.screen = [](KilnUiScreen* out) -> KilnResult {  // the previous frame was always in play
        out->available = 1;
        out->ui_state = KILN_UI_STATE_PLAY;
        out->hud_screen = 1;
        return KILN_OK;
    };
    gate.header = {sizeof gate, KILN_GATE_FUNCTIONS_VERSION};
    gate.state = [](uint32_t) -> uint32_t { return KILN_GF_STATE_RESOLVED; };
    gate.tap_state = [](uint32_t, uint32_t) -> uint32_t { return KILN_GF_STATE_RESOLVED; };
    gate.subscribe = [](KilnOwner, const KilnGameFuncSubDesc* d, KilnGameFuncFn, void* u, KilnHandle* h) -> KilnResult {
        if (d->destroy_user) d->destroy_user(u);  // unused in this fake
        *h = 1;
        return KILN_OK;
    };
    gate.subscribe_tap = [](KilnOwner, const KilnGameFuncTapDesc* d, KilnGameTapFn f, void* u, KilnHandle* h) -> KilnResult {
        if (d->func_id == gf::ui::gameUiFrame::kStableId && d->tap_index == gf::ui::gameUiFrame::tap_confirmInsert::kTapIndex) {
            ++installed;
            tap = f;
            user = u;
            destroy = d->destroy_user;
        } else if (d->destroy_user) d->destroy_user(u);
        *h = 2;
        return KILN_OK;
    };
    gate.unsubscribe = [](KilnHandle) -> KilnResult { return KILN_OK; };
    gate.call = [](KilnOwner, uint32_t id, KilnCallFrame* frame) -> KilnResult {
        assert(id == gf::ui::entityScreenToggle::kStableId);
        assert(frame->gpr[0] == reinterpret_cast<uintptr_t>(published) && frame->gpr[1] == 46);
        ++calls;
        if (nested) {
            nested = false;
            insert();
        }
        frame->rax = returned;
        return fault ? KILN_GF_ERR_FAULTED : KILN_OK;
    };
    KilnApi api{};
    api.size = sizeof api;
    api.side = []() -> uint32_t { return KILN_SIDE_CLIENT; };
    api.session = [](KilnSessionInfo* s) -> KilnResult { *s = session; return KILN_OK; };
    api.register_service = [](KilnOwner, KilnStr, const void*) -> KilnResult { return KILN_OK; };
    api.service = [](KilnStr s, uint32_t) -> const void* {
        auto name = std::string_view(s.ptr, s.len);
        if (name == KILN_TYPES_SERVICE) return &types;
        if (name == KILN_GATE_FUNCTIONS_SERVICE) return &gate;
        if (name == KILN_UI_SERVICE) return &ui;
        return nullptr;
    };
    api.symbol = [](KilnStr, uintptr_t* out) -> KilnResult { *out = reinterpret_cast<uintptr_t>(&published); return KILN_OK; };
    api.feature = [](KilnStr s) { return std::string_view(s.ptr, s.len) != "ui.character_editor.preview"; };
    api.constant = [](KilnStr s, int64_t* out) -> KilnResult {
        auto name = std::string_view(s.ptr, s.len);
        if (name == "ui/ui.data") *out = offsetof(App, ui);
        else if (name == "ui/state.play") *out = offsetof(State, current);
        else if (name == "ui/state.ui_state") *out = offsetof(State, page);
        else if (name == "ui/play.hud_screen") *out = offsetof(Play, hud);
        else *out = name == "ui/customization_page.tab_stride" ? 4096 : 8;
        return KILN_OK;
    };
    return api;
}

uint64_t request() {
    uint64_t id = 0;
    assert(kTable.open(99, &id) == KILN_OK && id);
    return id;
}

void result(uint64_t id, uint32_t reason) {
    KilnCharEditorEvent ev[4]{};
    uint32_t n = 0;
    assert(kTable.poll_events(ev, 4, &n) == KILN_OK);
    assert(n == 1 && ev[0].kind == KILN_CHAR_EDITOR_EV_OPEN_RESULT && ev[0].tab_id == id && ev[0].tab_index == reason);
}
}  // namespace

int main(int argc, char**) {
    auto api = setup();
    initialize(&api, 1);
    after();
    assert(!installed);
    session.worlds[KILN_WORLD_CLIENT] = 0;
    result(request(), KILN_CHAR_EDITOR_OPEN_NOT_IN_WORLD);
    assert(!installed);
    session.worlds[KILN_WORLD_CLIENT] = 1;
    auto id = request();
    after();
    assert(installed == 1);
    published = nullptr;
    insert();
    assert(!calls && kTable.cancel_open(99, id) == KILN_OK);

    published = &other;
    id = request();
    play.hud = 43;
    insert();
    assert(!calls && g_core.open_waiting());
    state.page = 0;
    insert();
    assert(!calls);
    result(id, KILN_CHAR_EDITOR_OPEN_NOT_IN_WORLD);

    state.page = KILN_UI_STATE_PLAY;
    play.hud = 1;
    id = request();
    ++session.sessions[KILN_WORLD_CLIENT];
    insert();
    assert(!calls);
    result(id, KILN_CHAR_EDITOR_OPEN_NOT_IN_WORLD);

    id = request();
    returned = 0x100;  // the game only sets AL, zero if the command did not fit
    insert();
    assert(calls == 1 && !g_core.open_waiting());
    result(id, KILN_CHAR_EDITOR_OPEN_NOT_SEEN);

    id = request();
    nested = true;
    returned = 1;
    insert();
    assert(calls == 2 && g_core.open_waiting());
    session.worlds[KILN_WORLD_CLIENT] = 0;
    after();  // a frame that skipped the insertion point
    result(id, KILN_CHAR_EDITOR_OPEN_NOT_IN_WORLD);

    session.worlds[KILN_WORLD_CLIENT] = 2;
    ++session.sessions[KILN_WORLD_CLIENT];
    id = request();
    if (argc > 1) shutdown();
    else fault = true;
    insert();
    result(id, KILN_CHAR_EDITOR_OPEN_UNAVAILABLE);
    assert(calls == (fault ? 3 : 2) && installed == 1 && kTable.open(99, &id) == KILN_ERR_UNAVAILABLE);
    if (destroy) destroy(user);
    std::puts("character_editor_open_test: ALL PASSED");
}
