// SPDX-License-Identifier: MIT
// The production table, call wrappers and menu command sequence over an in-memory game.
#include <cassert>
#include <cstdio>
#include <cstdlib>
static void* GetModuleHandleW(const wchar_t*) { return nullptr; }
#include "../sessions.cpp"

namespace kui {
const KilnApi* g_api{};
KilnOwner g_owner = 77;
uint64_t clock_ms = 100;
uint64_t now_ms() { return clock_ms; }
namespace native_images {
uint32_t picture_resolve(KilnOwner o, KilnHandle h, const void* widget) {
    assert(o == 2 && h == 42 && widget);
    return 123;
}
}
}

namespace {
using namespace kui::sessions;
const auto* table = kui::sessions_table();
struct Queue {
    uint64_t used_pad{};
    Address* entries{};
    uint64_t count{}, capacity = 4;
    uint32_t used{};
} queue;
Address entries[4];
uint8_t commands[4][1028];
uint8_t live[]{17, 23, 43, 44, 30};
uint8_t data[64], save[1600], app[32], pg[24], root[24], bundle[256];
Address root_ptr = reinterpret_cast<Address>(root);
uint32_t session_state{}, fail{};
KilnHandle handle{};
int subscriptions{}, originals{}, scopes{};
float current_gap{};
std::vector<KilnHandle> clicks;
std::vector<float> widths;
std::vector<uint32_t> pictures;
std::vector<std::string> titles;

void reset_queue() {
    queue.count = queue.used = 0;
    data[layout.starting] = 0;
}
void push(uint8_t id) {
    const auto i = queue.count++;
    assert(i < queue.capacity);
    commands[i][0] = id;
    entries[i] = reinterpret_cast<Address>(commands[i]);
    queue.used += sizeof commands[i];
}

KilnResult dispatch(KilnOwner owner, uint32_t id, KilnCallFrame* f) {
    using namespace gf::detail;
    assert(owner == kui::g_owner);
    if (id == fail) return KILN_ERR_UNAVAILABLE;
    switch (id) {
    case ui::uiScopeOpen::kStableId:
        ++scopes;
        put(read_arg<Address, 0>(f) + layout.node, Address{77});
        break;
    case ui::frameEnd::kStableId: --scopes; break;
    case ui::frameSetSize::kStableId:
        widths.push_back(std::bit_cast<Size>(read_arg<uint64_t, 1>(f)).width);
        break;
    case ui::playSelectTile::kStableId: {
        const auto* image = read_arg<const Image*, 0>(f);
        uint32_t actual = image->front();
        assert(scopes == 1);
        if (tile_image) tile_picture(nullptr, &actual, image);
        pictures.push_back(actual);
        break;
    }
    case ui::mainMenuEntry::kStableId:
    case ui::playSelectTileTexts::kStableId: {
        const auto* t = id == ui::mainMenuEntry::kStableId ? read_arg<const Label*, 1>(f) : read_arg<const Label*, 0>(f);
        titles.emplace_back(t->text, t->length);
        break;
    }
    case ui::pushTextCommand::kStableId: {
        const auto* text = read_arg<const Label*, 1>(f);
        assert(text->length == 1 && *text->text == '*');  // gate callbacks never see the secret
        push(layout.text);
        break;
    }
    case ui::closeServerBrowser::kStableId: push(layout.close); break;
    case ui::joinServer::kStableId:
        push(layout.join);
        std::memcpy(commands[queue.count - 1] + 1, read_arg<const void*, 1>(f), 34);
        data[layout.starting] = 1;
        break;
    case ui::postListWorlds::kStableId:
        assert((read_arg<uint32_t, 2>(f) == layout.page));
        push(layout.list);
        break;
    case ui::postSelectCharacter::kStableId:
        assert((read_arg<uint16_t, 2>(f) == 4));
        push(layout.choose_char);
        break;
    case ui::postSelectWorld::kStableId:
        assert((read_arg<uint16_t, 1>(f) == 258));
        push(layout.choose_world);
        break;
    case ui::postSessionArea::kStableId:
        push(layout.area);
        commands[queue.count - 1][1] = read_arg<uint8_t, 1>(f);
        break;
    case ui::postSaveSettings::kStableId: push(live[4]); break;
    case ui::postStart::kStableId: push(layout.play); break;
    default: assert(false);
    }
    write_ret(f, true);
    return KILN_OK;
}

bool original_entry(void*, const void*) { ++originals; titles.emplace_back("Play"); return true; }
void original_box(void*, void*) { assert(!scopes); ++originals; }
void* original_focus(void* g, void*) { return g; }
void* original_row(void* scope, const void*, float gap) { current_gap = gap; return scope; }
void original_size(void*, uint64_t size) { widths.push_back(std::bit_cast<Size>(size).width); }
void record(KilnHandle h) { assert(callback); clicks.push_back(h); }
void remove_self(KilnHandle h) { assert(table->remove(1, h) == KILN_OK); }

void mock() {
    static KilnApi api{};
    api.session = [](KilnSessionInfo* info) -> KilnResult { info->state = session_state; return KILN_OK; };
    api.service = [](KilnStr, uint32_t) -> const void* { return nullptr; };
    api.path = [](int32_t kind, char* p, size_t, size_t* n) -> KilnResult {
        assert(kind == KILN_PATH_STATE);
        p[0] = '.';
        *n = 1;
        return KILN_OK;
    };
    kui::g_api = &api;
    static KilnGateFunctionsApi gate{};
    gate.header.size = sizeof gate;
    gate.state = [](uint32_t) -> uint32_t { return KILN_GF_STATE_RESOLVED; };
    gate.call = dispatch;
    gate.subscribe = [](KilnOwner, const KilnGameFuncSubDesc*, KilnGameFuncFn, void*, KilnHandle* h) -> KilnResult {
        ++subscriptions;
        *h = ++handle;
        return KILN_OK;
    };
    gate.unsubscribe = [](KilnHandle) -> KilnResult { --subscriptions; return KILN_OK; };
    gate.wrap_call = [](KilnOwner, KilnStr name, const KilnHookOrder*, void*, void** next, KilnHandle* h) -> KilnResult {
        std::string_view key(name.ptr, name.len);
        if (key.ends_with("#playEntry")) *next = reinterpret_cast<void*>(&original_entry);
        else if (key.ends_with("#sessionStarterTile")) *next = reinterpret_cast<void*>(&original_box);
        else if (key.ends_with("#tileFocus")) *next = reinterpret_cast<void*>(&original_focus);
        else if (key.ends_with("#tileRow")) *next = reinterpret_cast<void*>(&original_row);
        else if (key.ends_with("Size")) *next = reinterpret_cast<void*>(&original_size);
        else assert(key.ends_with("#picture"));
        ++subscriptions;
        *h = ++handle;
        return KILN_OK;
    };
    gf::bind(&gate);
    initialized = true;
    layout.root = reinterpret_cast<Address>(&root_ptr);
    layout.config = 8;
    layout.size = 8;
    layout.background = 24;
    layout.node = 8;
    layout.data = 16;
    layout.queue = 8;
    layout.count = offsetof(Queue, count);
    layout.capacity = offsetof(Queue, capacity);
    layout.entries = offsetof(Queue, entries);
    layout.used = offsetof(Queue, used);
    queue.entries = entries;
    layout.starting = 16;
    layout.option = 17;
    layout.error_visible = 13;
    layout.text_length = 1026;
    layout.page = 32;
    layout.list = 142;
    layout.text = 46;
    layout.password = 41;
    layout.close = 39;
    layout.join = 42;
    layout.choose_char = live[0];
    layout.choose_world = live[1];
    layout.area = live[2];
    layout.play = live[3];
    layout.erase = 26;
    layout.player_count = 56;
    layout.first_player = 40;
    layout.access_offset = 8;
    layout.save_settings = live[4];
    layout.save_id = reinterpret_cast<Address>(&live[4]);
    data[layout.player_count] = 1;
    for (int i = 0; i < 4; ++i) layout.ids[i] = reinterpret_cast<Address>(live + i);
    layout.writes = layout.tiles = true;
    put(root_ptr + layout.config, bundle);
    put(root_ptr + layout.data, data);
    put(reinterpret_cast<Address>(data), root);
    put(reinterpret_cast<Address>(data) + layout.queue, &queue);
    put(reinterpret_cast<Address>(bundle) + layout.size, Size{305, 190});
    bundle[layout.background] = 34;
    intro = {48, 32, 8};
    put(reinterpret_cast<Address>(bundle) + 48, int32_t{32});
    bundle[52] = 2;
    bundle[120] = 51;
    layout.save = 8;
    layout.app = 16;
    put(reinterpret_cast<Address>(pg) + layout.save, save);
    put(reinterpret_cast<Address>(pg) + layout.app, app);
    layout.mode = 4;
    layout.play_slot = 8;
    layout.play_valid = 10;
    layout.adventure = 11;
    layout.selected_world = 8;
    layout.selected_character = 10;
    layout.valid_world = 12;
    layout.valid_character = 13;
    layout.list_state = 14;
    layout.worlds = {15, 32, 24, 240, 8};
    layout.characters = {16, 512, 24, 384, 8};
    save[layout.list_state] = 3;
    save[32 + 240 + 24] = 2;
    save[512 + 72] = 3;
    put(reinterpret_cast<Address>(save) + 32 + 240 + 24 + 8, label("Garden"));
}

KilnHandle subscribe(KilnOwner owner, uint32_t location, const char* title, int order = 0, KilnHandle picture = 0) {
    KilnMenuItem spec{sizeof spec, location, order, 1, picture, {title, std::strlen(title)}, {}, &record};
    KilnHandle h{};
    assert(table->add(owner, &spec, &h) == KILN_OK);
    return h;
}

void buttons() {
    auto a = subscribe(1, KILN_MENU_TILE, "One", 3);
    auto b = subscribe(2, KILN_MENU_TILE, "Two", -1, 42);
    auto c = subscribe(2, KILN_MENU_BEFORE_PLAY, "Custom");
    assert(table->remove(1, b) == KILN_ERR_NOT_FOUND);
    const uint8_t desc[32]{};
    assert(play(nullptr, desc));
    assert((titles == std::vector<std::string>{"Custom", "Play"}));
    assert((clicks == std::vector<KilnHandle>{c}));
    auto draw = [](unsigned count) {
        uint64_t config[4]{4, 0, 0, 2};
        widths.clear();
        assert(focus(config, config) == config);
        assert(config[0] == (count ? 6 : 4) && config[3] == (count ? 1 : 2));
        assert(tile_row(config, nullptr, 10) == config && current_gap == 10);
        tile_box(nullptr, nullptr);
        const auto size = std::bit_cast<uint64_t>(Size{305, 190});
        start_size(nullptr, size);
        join_size(nullptr, size);
        assert(widths.size() == count + 2);
        for (float w : widths) assert(w == (610.f - 10.f * count) / (count + 2));
    };
    draw(2);
    assert((clicks == std::vector<KilnHandle>{c, b, a}));
    assert((pictures == std::vector<uint32_t>{123, 51}));
    const auto stale = snapshot(KILN_MENU_TILE);
    kui::sessions_owner_retired(2);
    stale.front()->invoke();
    draw(1);
    assert((clicks == std::vector<KilnHandle>{c, b, a, a}));
    assert(table->remove(1, a) == KILN_OK);
    assert(!active() && !subscriptions && originals == 3);
    assert(row.fit({305, 190}).width == 305);
    KilnMenuItem one{sizeof one, KILN_MENU_TILE, 1, 1, 0, {"Once", 4}, {}, &remove_self};
    assert(table->add(1, &one, &a) == KILN_OK);
    uint64_t config[4]{4, 0, 0, 2};
    focus(config, config);
    tile_row(config, nullptr, 10);
    tile_box(nullptr, nullptr);
    assert(hooks.size && hooks.join_size);  // the two built-in tiles must still fit this frame
    const auto size = std::bit_cast<uint64_t>(Size{305, 190});
    start_size(nullptr, size);
    join_size(nullptr, size);
    assert(!subscriptions && row.items.empty());
    for (int i = 0; i < 100; ++i) subscribe(10 + i, KILN_MENU_TILE, "Many");
    config[0] = 4;
    config[3] = 2;
    focus(config, config);
    tile_row(config, nullptr, 10);
    const auto many = row.fit({305, 190});
    assert(many.width > 0 && current_gap > 0 && std::abs(many.width * 102 + current_gap * 101 - 620) < .01f);
    end_row();
    for (int i = 0; i < 100; ++i) kui::sessions_owner_retired(10 + i);
    assert(!active() && !subscriptions);
    puts("menu sessions: two owners, retirement, focus, both game sizes, image and slide, Play order passed");
}

KilnMenuState inspect(KilnOwner o, KilnMenuSlot* slots = nullptr) {
    KilnMenuState result{};
    result.size = sizeof result;
    result.slots = slots;
    assert(table->read(o, &result) == KILN_OK);
    return result;
}

void tick() {
    requests.frame();
    ++kui::clock_ms;
    menu();
}

void worlds() {
    KilnMenuSlot records[52]{};
    assert(!inspect(1, records).ready);
    menu();
    assert(queue.count == 1 && commands[0][0] == layout.list);
    reset_queue();
    KilnCallFrame pregame_args{};
    KilnGameFuncCall menu_call{};
    menu_call.frame = &pregame_args;
    gf::detail::write_arg<0>(&pregame_args, pg);
    gf::detail::write_arg<1>(&pregame_args, uint8_t{2});
    gf::emf::pregameState::BeforeEvent entered(&menu_call);
    state(entered);
    tick();
    auto state = inspect(1, records);
    assert(state.ready && !state.busy && state.worlds == 1 && state.characters == 1);
    assert(records[0].slot == 258 && records[1].slot == 4);
    assert(std::string_view(records[0].name, records[0].length) == "Garden");
    auto begin = [] { return table->start(1, 258, 4, KILN_MENU_HOSTED); };
    assert(table->start(1, 512, 4, 0) == KILN_MENU_INVALID);
    assert(table->start(1, 1, 4, 0) == KILN_MENU_PENDING);
    tick();
    assert(inspect(1).result == KILN_MENU_INVALID && !queue.count);
    assert(begin() == KILN_MENU_PENDING && table->cancel(2) == KILN_MENU_TOO_LATE);
    assert(table->start(2, 1, 4, 0) == KILN_MENU_BUSY && inspect(2).result == KILN_MENU_IDLE);
    assert(table->cancel(1) == KILN_MENU_CANCELLED);
    tick();
    assert(!queue.count && inspect(1).result == KILN_MENU_CANCELLED);
    assert(table->start(3, 258, 4, 0) == KILN_MENU_PENDING);
    kui::sessions_owner_retired(3);
    tick();
    assert(!queue.count && !inspect(1).busy);
    assert(begin() == KILN_MENU_PENDING);
    live[1] = 26; // stale layout now points at Delete
    tick();
    assert(!queue.count && inspect(1).result == KILN_MENU_NOT_READY);
    live[1] = 23;
    tick();
    fail = ui::postSelectWorld::kStableId;
    assert(begin() == KILN_MENU_PENDING);
    tick();
    assert(!queue.count && !queue.used && inspect(1).result == KILN_MENU_UNAVAILABLE);
    fail = 0;
    assert(begin() == KILN_MENU_PENDING);
    tick();
    assert(queue.count == 2 && commands[0][0] == 17 && commands[1][0] == 23);
    reset_queue();
    save[8] = app[8] = 2;
    save[9] = app[9] = 1;
    save[10] = 4;
    save[12] = save[13] = app[10] = 1;
    tick();
    assert(!queue.count);
    save[10] = 5;
    tick();
    assert(inspect(1).result == KILN_MENU_CHANGED && !queue.count);
    save[10] = 4;
    assert(begin() == KILN_MENU_PENDING);
    tick();
    reset_queue();
    kui::clock_ms += 1000;
    fail = ui::postStart::kStableId;
    tick();
    assert(!queue.count && !queue.used && !data[layout.starting] && inspect(1).result == KILN_MENU_UNAVAILABLE);
    fail = 0;
    assert(begin() == KILN_MENU_PENDING);
    tick();
    reset_queue();
    kui::clock_ms += 1000;
    tick();
    // The player's setting is Offline. Host must save Friends before the area and start commands.
    assert(data[48] == 2 && queue.count == 3);
    assert(commands[0][0] == live[4] && inspect(1).access == KILN_ACCESS_FRIENDS);
    assert(commands[1][0] == 43 && commands[1][1] == 2 && commands[2][0] == 44);
    assert(data[layout.starting] && table->cancel(1) == KILN_MENU_TOO_LATE);
    KilnCallFrame args{};
    KilnGameFuncCall call{};
    call.frame = &args;
    uint8_t result = 0;
    gf::detail::write_arg<0>(&args, &result);
    gf::detail::write_arg<1>(&args, save);
    gf::emf::characterSelected::AfterEvent e(&call);
    check(e);
    assert(!result);
    app[8] = 1;
    check(e);
    assert(result == 0x1f);
    app[8] = 2;
    session_state = KILN_SESSION_HOST;
    requests.frame();
    assert(inspect(1).result == KILN_MENU_STARTED && inspect(1).world == 258 && inspect(1).character == 4);
    assert(inspect(1).last_access == KILN_ACCESS_FRIENDS);
    assert(begin() == KILN_MENU_IN_WORLD && table->join(1, {}, {}) == KILN_MENU_IN_WORLD);
    session_state = KILN_SESSION_NONE;
    reset_queue();
    tick();
    puts("menu sessions: lists, cloud and local, refusal, contention, cancellation, selection and final guard passed");
}

void hosting() {
    uint8_t image[128]{};
    const Address base = reinterpret_cast<Address>(image);
    image[64] = 1;
    put(base + 12, uint32_t{96});
    assert(save_command(base, base + 96, 227, 4, 64, 8) == 29);
    assert(save_command(base, base + 96, 231, 4, 64, 8) == 25);
    image[66] = 1;
    assert(!save_command(base, base + 96, 227, 4, 64, 8));

    auto prepare = [](uint8_t current, uint8_t wish, uint8_t mode = KILN_MENU_HOSTED) {
        session_state = KILN_SESSION_NONE;
        requests.pregame = reinterpret_cast<Address>(pg);
        reset_queue();
        data[48] = current;
        tick();
        assert(table->start_with_access(1, 258, 4, mode, wish) == KILN_MENU_PENDING);
        tick();
        assert(queue.count == 2 && data[48] == current);
        reset_queue();
        kui::clock_ms += 1000;
    };
    auto entered = [] {
        session_state = KILN_SESSION_HOST;
        requests.frame();
        assert(inspect(1).result == KILN_MENU_STARTED);
    };
    History disk;
    disk.load();
    assert(disk.last_access == KILN_ACCESS_FRIENDS);
    std::ofstream(disk.file) << "258 4 2 0 0 0\n";
    disk.load();
    assert(disk.last_access == KILN_ACCESS_UNKNOWN && disk.last.world == 258);
    for (uint8_t current : {0, 1, 2, 3}) {
        for (uint8_t wish : {255, 1, 2, 3}) {
            const auto expected = wish != 255 ? wish : current ? current : 2;
            const unsigned n = expected != current;
            prepare(current, wish);
            tick();
            assert(data[48] == expected && queue.count == 2 + n && (!n || commands[0][0] == live[4]));
            assert(commands[n][0] == layout.area && commands[n][1] == KILN_MENU_HOSTED && commands[n + 1][0] == layout.play);
            entered();
            disk.load();
            assert(inspect(1).last_access == expected && disk.last_access == expected);
            prepare(current, wish, KILN_MENU_OFFLINE);
            tick();
            assert(queue.count == 2 && commands[0][0] == layout.area && !commands[0][1] && data[48] == current);
            entered();
            assert(inspect(1).mode == KILN_MENU_OFFLINE && inspect(1).last_access == expected);
        }
    }
    prepare(0, 3);
    data[48] = 1;
    tick();
    assert(inspect(1).result == KILN_MENU_CHANGED && !queue.count && data[48] == 1);
    prepare(0, 255);
    live[4] = layout.erase;
    tick();
    assert(inspect(1).result == KILN_MENU_ACCESS_UNAVAILABLE && !queue.count && !data[48]);
    prepare(1, 255);
    tick();
    assert(queue.count == 2 && data[48] == 1);
    entered();
    live[4] = layout.save_settings;
    layout.access_offset = 0;
    prepare(1, 255);
    tick();
    assert(queue.count == 2 && data[48] == 1 && inspect(1).access == KILN_ACCESS_UNKNOWN);
    entered();
    assert(inspect(1).last_access == KILN_ACCESS_UNKNOWN);
    prepare(1, 3);
    tick();
    assert(!queue.count && data[48] == 1 && inspect(1).result == KILN_MENU_ACCESS_UNAVAILABLE);
    layout.access_offset = 8;
    prepare(0, 255);
    fail = ui::postSaveSettings::kStableId;
    tick();
    assert(inspect(1).result == KILN_MENU_ACCESS_UNAVAILABLE && !queue.count && !data[48]);
    fail = 0;
    prepare(0, 3);
    queue.capacity = 2;
    tick();
    kui::clock_ms += 15001;
    tick();
    assert(!queue.count && !data[48] && inspect(1).result == KILN_MENU_NOT_READY);
    queue.capacity = 4;
    for (bool changed : {false, true}) {
        prepare(0, 3);
        tick();
        assert(queue.count == 3 && data[48] == 3);
        reset_queue();
        KilnCallFrame args{};
        KilnGameFuncCall call{};
        call.frame = &args;
        uint8_t desc[16]{};
        desc[layout.error_visible] = 1;
        gf::detail::write_arg<0>(&args, desc);
        ui::errorWindow::BeforeEvent e(&call);
        error(e);
        if (changed) data[48] = 2;
        ui::gameUiFrame::AfterEvent end(&call);
        frame(end);
        menu();
        assert(inspect(1).result == KILN_MENU_GAME_ERROR && inspect(1).last_access == KILN_ACCESS_UNKNOWN);
        if (changed) assert(data[48] == 2 && !queue.count);
        else assert(!data[48] && queue.count == 1 && commands[0][0] == live[4]);
    }
    assert(table->start_with_access(1, 258, 4, 2, 0) == KILN_MENU_INVALID);
    assert(table->start_with_access(1, 258, 4, 2, 4) == KILN_MENU_INVALID);
    puts("menu sessions: 16 hosted and 16 offline pairs, save switch, failure, player edits and history passed");
}

void joins() {
    const char* password = std::getenv("KILN_TEST_SECRET");
    assert(password && *password);
    const KilnStr secret{password, std::strlen(password)};
    const KilnStr target{"127.0.0.1:15637", 15};
    assert(table->join(1, target, secret) == KILN_MENU_WRONG_THREAD);
    callback = ++serial;
    assert(table->join(1, {"127.0.0.1:0", 11}, secret) == KILN_MENU_INVALID);
    assert(table->join(1, target, {"", 1025}) == KILN_MENU_INVALID);
    fail = ui::joinServer::kStableId;
    assert(table->join(1, target, secret) == KILN_MENU_UNAVAILABLE && !queue.count && !queue.used);
    fail = 0;
    assert(table->join(1, target, secret) == KILN_MENU_PENDING && queue.count == 3);
    assert(commands[0][0] == 41 && commands[1][0] == 39 && commands[2][0] == 42);
    assert(!std::memcmp(commands[0] + 2, password, secret.len));
    assert(table->cancel(1) == KILN_MENU_CANCELLED && !queue.count && !queue.used && !data[layout.starting]);
    for (unsigned i = 2; i < 1028; ++i) assert(!commands[0][i]);
    assert(table->join(1, target, {}) == KILN_MENU_PENDING && queue.count == 2);
    callback = 0;
    assert(table->cancel(1) == KILN_MENU_TOO_LATE);
    KilnCallFrame args{};
    KilnGameFuncCall call{};
    call.frame = &args;
    uint8_t desc[16]{};
    desc[layout.error_visible] = 1;
    desc[12] = 57;
    gf::detail::write_arg<0>(&args, desc);
    ui::errorWindow::BeforeEvent e(&call);
    error(e);
    assert(inspect(1).result == KILN_MENU_GAME_ERROR && inspect(1).game_error == 57 && !*inspect(1).server);
    ui::gameUiFrame::AfterEvent end(&call);
    frame(end);
    reset_queue();
    menu();
    callback = ++serial;
    assert(table->join(1, target, secret) == KILN_MENU_PENDING);
    callback = 0;
    gf::detail::write_arg<1>(&args, commands[2]);
    ui::pregameCommand::BeforeEvent cmd(&call);
    command(cmd);
    session_state = KILN_SESSION_REMOTE;
    frame(end);
    assert(inspect(1).result == KILN_MENU_STARTED);
    assert(table->join(1, target, secret) == KILN_MENU_IN_WORLD);
    assert(table->start(1, 1, 4, 0) == KILN_MENU_IN_WORLD);
    History disk;
    disk.load();
    assert(disk.last.world == 258 && disk.server.ip == 0x7f000001 && disk.server.port == 15637);
    assert(std::string_view(inspect(1).server) == "127.0.0.1:15637");
    kui::sessions_owner_retired(1);
    kui::sessions_owner_retired(2);
    assert(!active() && !subscriptions);
    puts("menu sessions: thread, rollback, game error, password withdrawal, successful destinations passed");
}
}  // namespace

int main() {
    assert(table && table->header.size == sizeof(KilnUiSessionsApi));
    assert(!kui::sessions::active());
    puts("menu sessions: idle publication passed");
    mock();
    buttons();
    worlds();
    hosting();
    joins();
    kui::sessions_unload();
}
