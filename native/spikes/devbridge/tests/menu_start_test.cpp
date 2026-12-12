// SPDX-License-Identifier: MIT
// load_world's state machine (src/menu_start.h) against a fake game: fake save state (save2), game app, UI and pregame
// objects, fake command posters and a fake pregame dispatcher that applies what was posted, as the game does. The layout
// numbers below are a test fixture (the values of one game client); the code under test has none of its own.
#include <doctest.h>

#include <cstring>
#include <deque>
#include <string>
#include <thread>
#include <vector>

#include "menu_start.h"

using namespace kiln::devbridge;

namespace {

MenuLayout fixture_layout() {
    MenuLayout l;
    l.pregame_game_app = 0x28;
    l.pregame_save2 = 0x140;
    l.ui_data = 0xD0;
    l.queue_count = 0x10;
    l.ui_command_queue = 0x34320;
    l.mode = 0x35608;
    l.session_name = 0x35648;
    l.play_slot = 0x356B8;
    l.play_slot_set = 0x356BA;
    l.adventure = 0x358D0;
    l.world_list_job = 0x9C0;
    l.world_list_state = 0x9C4;
    l.world_records = 0x9D0;
    l.world_storage_stride = 0xFA0;
    l.world_record_size = 0x190;
    l.world_record_name = 0x58;
    l.character_list_job = 0x2AC8;
    l.character_records = 0x2AD8;
    l.character_storage_stride = 0x5600;
    l.character_record_size = 0x560;
    l.character_record_name = 0x10;
    l.selected_world = 0x7024B;
    l.selected_world_valid = 0x7024D;
    l.selected_character = 0x7024E;
    l.selected_character_valid = 0x70250;
    return l;
}

// the same fields somewhere else, as another build would have them (nothing may be read at the fixture's places)
MenuLayout shifted_layout() {
    MenuLayout l = fixture_layout();
    l.pregame_game_app = 0x30;
    l.pregame_save2 = 0x148;
    l.ui_data = 0xD8;
    l.queue_count = 0x18;
    l.ui_command_queue = 0x34340;
    l.mode = 0x35628;
    l.session_name = 0x35668;
    l.play_slot = 0x356D8;
    l.play_slot_set = 0x356DA;
    l.adventure = 0x358F0;
    l.world_list_job = 0x9E0;
    l.world_list_state = 0x9E4;
    l.world_records = 0x9F0;
    l.world_storage_stride = 0xFC0;
    l.world_record_size = 0x1B0;
    l.character_list_job = 0x2AE8;
    l.character_records = 0x2AF8;
    l.character_storage_stride = 0x5700;
    l.character_record_size = 0x580;
    l.selected_world = 0x7026B;
    l.selected_world_valid = 0x7026D;
    l.selected_character = 0x7026E;
    l.selected_character_valid = 0x70270;
    return l;
}

struct FakeGame {
    std::vector<uint8_t> save2 = std::vector<uint8_t>(0x71000, uint8_t{0});
    std::vector<uint8_t> app = std::vector<uint8_t>(0x36000, uint8_t{0});
    std::vector<uint8_t> ui_data = std::vector<uint8_t>(0x35000, uint8_t{0});
    alignas(8) uint8_t queue[0x40] = {};
    alignas(8) uint8_t ui_obj[0x100] = {};
    alignas(8) uint8_t pregame[0x200] = {};
    std::deque<std::string> texts;  // record names (stable addresses)
    struct Post {
        uint8_t cmd;
        uint16_t value;
        std::thread::id thread;
        void* ui;
    };
    std::vector<Post> posts;
    size_t applied = 0;
    bool server_running = false, player = false, any_running = false, started = false, queue_full = false;
    MenuStart* menu = nullptr;  // set: 0x28 runs Start Play as the game does (the guard, back to the menu on 0x1F)
    int refused_starts = 0;     // Start Play runs that the character check stopped ("No Character selected")
    size_t foreign_queued = 0;  // commands other code queued that the game has not run yet (the menu's own clicks)
    bool queue_unreadable = false;
    uint64_t now = 1000;
    std::vector<std::string> log;
    std::vector<uintptr_t> unreadable;  // addresses whose read fails

    MenuLayout lay;
    explicit FakeGame(const MenuLayout& layout = fixture_layout()) : lay(layout) {
        const uintptr_t a = reinterpret_cast<uintptr_t>(app.data()), s = reinterpret_cast<uintptr_t>(save2.data());
        const uintptr_t d = reinterpret_cast<uintptr_t>(ui_data.data()), q = reinterpret_cast<uintptr_t>(queue);
        std::memcpy(pregame + lay.pregame_game_app, &a, 8);
        std::memcpy(pregame + lay.pregame_save2, &s, 8);
        std::memcpy(ui_obj + lay.ui_data, &d, 8);
        std::memcpy(ui_data.data() + lay.ui_command_queue, &q, 8);
        save2[lay.world_list_state] = kWorldListLoaded;  // the lists are loaded
    }
    void* ui() { return ui_obj; }
    void put_name(std::vector<uint8_t>& mem, size_t at, const char* name) {
        texts.emplace_back(name);
        const char* p = texts.back().c_str();
        const uint64_t n = texts.back().size();
        std::memcpy(mem.data() + at, &p, 8);
        std::memcpy(mem.data() + at + 8, &n, 8);
    }
    void world(uint32_t storage, uint32_t index, uint8_t state, const char* name) {
        const size_t rec = lay.world_records + storage * lay.world_storage_stride + index * lay.world_record_size;
        save2[rec] = state;
        put_name(save2, rec + lay.world_record_name, name);
    }
    void character(uint32_t storage, uint32_t index, uint8_t state, const char* name) {
        const size_t rec = lay.character_records + storage * lay.character_storage_stride + index * lay.character_record_size;
        save2[rec] = state;
        put_name(save2, rec + lay.character_record_name, name);
    }
    void set16(std::vector<uint8_t>& mem, size_t at, uint16_t v) { std::memcpy(mem.data() + at, &v, 2); }
    void set32(std::vector<uint8_t>& mem, size_t at, uint32_t v) { std::memcpy(mem.data() + at, &v, 4); }
    // the queue's count as the game has it: what is posted and not yet run, plus what others queued
    void sync_queue() {
        const uint32_t n = static_cast<uint32_t>(posts.size() - applied + foreign_queued);
        std::memcpy(queue + lay.queue_count, &n, 4);
    }
    // The game's pregame dispatcher: runs the commands posted since the last call.
    void dispatch() {
        for (; applied < posts.size(); ++applied) {
            const Post& p = posts[applied];
            if (p.cmd == 0x11) {  // selectCharacter
                set16(save2, lay.selected_character, p.value);
                save2[lay.selected_character_valid] = 1;
            } else if (p.cmd == 0x16) {  // selectWorld, then playWorld
                set16(save2, lay.selected_world, p.value);
                save2[lay.selected_world_valid] = 1;
                set16(app, lay.play_slot, p.value);
                app[lay.play_slot_set] = 1;
                app[lay.adventure] = 0;
                const size_t rec = lay.world_records + (p.value >> 8) * lay.world_storage_stride +
                                   ((p.value & 0xFF) - 1) * lay.world_record_size;
                std::memcpy(app.data() + lay.session_name, save2.data() + rec + lay.world_record_name, 16);
            } else if (p.cmd == 0x28) {
                if (!menu) {
                    started = true;
                    continue;
                }
                // Start Play: the main menu is left, Start Play's character check runs (the guard is its post-hook)
                menu->on_menu_state(pg(), 2);
                menu->on_other_state(pg(), 3, 0);
                uint8_t result[16] = {};
                menu->guard(result, s2());
                if (result[0] == kNoCharacterSelected) {  // "No Character selected": back to the main menu
                    ++refused_starts;
                    menu->on_other_state(pg(), 3, 2);
                    menu->on_menu_state(pg(), 0);
                } else {
                    started = true;
                }
            }
        }
    }
    MenuStart::Deps deps() {
        MenuStart::Deps d;
        d.read = [this](uintptr_t a, void* out, size_t n) {
            for (uintptr_t u : unreadable)
                if (a <= u && u < a + n) return false;
            if (queue_unreadable && a == reinterpret_cast<uintptr_t>(ui_obj) + lay.ui_data) return false;
            sync_queue();
            std::memcpy(out, reinterpret_cast<const void*>(a), n);
            return true;
        };
        d.select_character = [this](void* u, uint16_t slot) { return post(0x11, slot, u); };
        d.select_world = [this](void* u, uint16_t slot) { return post(0x16, slot, u); };
        d.session_area = [this](void* u, uint8_t area) { return post(0x27, area, u); };
        d.start = [this](void* u) { return post(0x28, 0, u); };
        d.world_ready = [this] { return server_running && player; };
        d.any_world_running = [this] { return any_running || server_running; };
        d.now_ms = [this] { return now; };
        d.log = [this](const std::string& s) { log.push_back(s); };
        d.layout = lay;
        return d;
    }
    MenuStart::Post post(uint8_t cmd, uint16_t value, void* u) {
        if (queue_full) return MenuStart::Post::Full;
        posts.push_back({cmd, value, std::this_thread::get_id(), u});
        return MenuStart::Post::Queued;
    }
    void* pg() { return pregame; }
    uintptr_t s2() { return reinterpret_cast<uintptr_t>(save2.data()); }
};

struct Capture {
    int calls = 0;
    LoadWorldResult last;
    MenuStart::Done done() {
        return [this](const LoadWorldResult& r) {
            ++calls;
            last = r;
        };
    }
};

LoadWorldRequest req(uint32_t world = 1, uint32_t character = 1, const char* name = "") {
    LoadWorldRequest r;
    r.world = world;
    r.character = character;
    r.expect_name = name;
    r.timeout_ms = 60000;
    return r;
}

// the LOCAL test world and character, plus the user's Steam character and world in the same slots
void standard_saves(FakeGame& g) {
    g.world(0, 0, kRecordExists, "My World 1");
    g.character(0, 0, kRecordExists, "Character 2");
    g.world(1, 0, kRecordExists, "Steam World");
    g.character(1, 0, kRecordExists, "Steam Hero");
}

// the request is posted, the game ran the selection, and frame B posted offline + start
void started(FakeGame& g, MenuStart& m, Capture& c, uint32_t timeout_ms, const char* name = "Character 2") {
    LoadWorldRequest r = req(1, 1, name);
    r.timeout_ms = timeout_ms;
    LoadWorldResult no;
    REQUIRE(m.request(r, c.done(), &no));
    m.on_ui_frame(g.ui());
    g.dispatch();
    m.on_ui_frame(g.ui());
    REQUIRE(g.posts.size() == 4);
    REQUIRE(g.posts[3].cmd == 0x28);
}

}  // namespace

TEST_CASE("menu layout: every number is needed; a request without a complete layout or the game's commands is unavailable") {
    CHECK(fixture_layout().complete());
    CHECK(shifted_layout().complete());
    CHECK_FALSE(MenuLayout{}.complete());
    uint32_t MenuLayout::* const fields[] = {
        &MenuLayout::pregame_game_app, &MenuLayout::pregame_save2, &MenuLayout::ui_data, &MenuLayout::ui_command_queue,
        &MenuLayout::queue_count, &MenuLayout::mode, &MenuLayout::session_name, &MenuLayout::play_slot,
        &MenuLayout::play_slot_set, &MenuLayout::adventure, &MenuLayout::world_list_job, &MenuLayout::world_list_state, &MenuLayout::world_records,
        &MenuLayout::world_storage_stride, &MenuLayout::world_record_size, &MenuLayout::world_record_name,
        &MenuLayout::character_list_job, &MenuLayout::character_records, &MenuLayout::character_storage_stride,
        &MenuLayout::character_record_size, &MenuLayout::character_record_name, &MenuLayout::selected_world,
        &MenuLayout::selected_world_valid, &MenuLayout::selected_character, &MenuLayout::selected_character_valid};
    for (auto f : fields) {
        MenuLayout l = fixture_layout();
        l.*f = 0;
        CHECK_FALSE(l.complete());
    }

    FakeGame g;
    standard_saves(g);
    LoadWorldResult no;
    Capture c;
    {
        auto d = g.deps();
        d.layout.mode = 0;
        MenuStart m(d);
        CHECK_FALSE(m.request(req(), c.done(), &no));
        CHECK(no.code == "unavailable");
        CHECK_FALSE(m.busy());
    }
    {
        auto d = g.deps();
        d.start = nullptr;
        MenuStart m(d);
        CHECK_FALSE(m.request(req(), c.done(), &no));
        CHECK(no.code == "unavailable");
    }
    {
        auto d = g.deps();
        d.any_world_running = nullptr;  // the "no world runs" check is not optional
        MenuStart m(d);
        CHECK_FALSE(m.request(req(), c.done(), &no));
        CHECK(no.code == "unavailable");
    }
}

TEST_CASE("load_world: frame A selects the LOCAL character and world, frame B checks them and posts offline + start") {
    FakeGame g;
    standard_saves(g);
    MenuStart m(g.deps());
    m.on_menu_state(g.pg(), 0);  // the main menu is up
    Capture c;
    LoadWorldResult no;
    REQUIRE(m.request(req(1, 1, "Character 2"), c.done(), &no));
    CHECK(g.posts.empty());  // nothing is posted outside the UI frame
    m.on_ui_frame(g.ui());   // frame A
    REQUIRE(g.posts.size() == 2);
    CHECK(g.posts[0].cmd == 0x11);
    CHECK(g.posts[0].value == 0x0001);  // LOCAL character 1: storage byte 0
    CHECK(g.posts[1].cmd == 0x16);
    CHECK(g.posts[1].value == 0x0001);  // LOCAL world slot 1
    CHECK(g.posts[0].ui == g.ui());
    CHECK(m.armed());  // the guard is on from here
    m.on_ui_frame(g.ui());  // the game has not run the commands yet: nothing more is posted
    CHECK(g.posts.size() == 2);
    g.dispatch();
    m.on_ui_frame(g.ui());  // frame B
    REQUIRE(g.posts.size() == 4);
    CHECK(g.posts[2].cmd == 0x27);
    CHECK(g.posts[2].value == 0);   // session area 0 = Offline
    CHECK(g.posts[3].cmd == 0x28);  // start
    m.on_menu_state(g.pg(), 2);     // the game leaves the main menu for Start Play
    g.now += 1000;
    g.server_running = true;  // the server world steps a second after the start, while the save still loads
    m.on_ui_frame(g.ui());
    CHECK(c.calls == 0);
    CHECK(m.armed());
    g.now += 14000;
    m.on_ui_frame(g.ui());
    CHECK(c.calls == 0);  // loading
    g.player = true;      // the local player is in the world
    m.on_ui_frame(g.ui());
    REQUIRE(c.calls == 1);
    CHECK(c.last.ok);
    CHECK(c.last.world == 1u);
    CHECK(c.last.character == 1u);
    CHECK(c.last.world_name == "My World 1");
    CHECK(c.last.character_name == "Character 2");
    CHECK(c.last.ms == 15000u);
    CHECK_FALSE(m.armed());  // the guard is off again
    CHECK_FALSE(m.busy());
    CHECK(m.session_world_name() == std::optional<std::string>("My World 1"));
}

TEST_CASE("load_world: the same flow on a layout with every number elsewhere reads only where the layout says") {
    FakeGame g(shifted_layout());
    standard_saves(g);
    MenuStart m(g.deps());
    m.on_menu_state(g.pg(), 0);
    Capture c;
    LoadWorldResult no;
    REQUIRE(m.request(req(1, 1, "Character 2"), c.done(), &no));
    m.on_ui_frame(g.ui());
    g.dispatch();
    m.on_ui_frame(g.ui());
    REQUIRE(g.posts.size() == 4);
    g.server_running = g.player = true;
    m.on_ui_frame(g.ui());
    REQUIRE(c.calls == 1);
    CHECK(c.last.ok);
    CHECK(c.last.world_name == "My World 1");
    // the fixture's places hold nothing in this game: a MenuStart told the old layout does not start anything
    FakeGame g2(shifted_layout());
    standard_saves(g2);
    auto d = g2.deps();
    d.layout = fixture_layout();
    MenuStart wrong(d);
    wrong.on_menu_state(g2.pg(), 0);
    Capture c2;
    REQUIRE(wrong.request(req(1, 1, "Character 2"), c2.done(), &no));
    wrong.on_ui_frame(g2.ui());
    wrong.on_ui_frame(g2.ui());
    CHECK(g2.posts.empty());
    CHECK_FALSE(wrong.armed());
}

TEST_CASE("load_world: requests from the bridge thread are only handed over; the UI frame does every post") {
    FakeGame g;
    standard_saves(g);
    MenuStart m(g.deps());
    m.on_menu_state(g.pg(), 0);
    Capture c;
    bool accepted = false;
    std::thread bridge([&] {
        LoadWorldResult no;
        accepted = m.request(req(), c.done(), &no);
    });
    bridge.join();
    REQUIRE(accepted);
    CHECK(g.posts.empty());
    m.on_ui_frame(g.ui());
    REQUIRE(g.posts.size() == 2);
    for (const auto& p : g.posts) CHECK(p.thread == std::this_thread::get_id());  // the UI frame's thread
}

TEST_CASE("load_world: a slot that does not exist, a wrong name and bad numbers are refused before anything is posted") {
    FakeGame g;
    standard_saves(g);
    g.world(0, 1, 1, "");  // LOCAL world slot 2 is empty (state 1)
    MenuStart m(g.deps());
    m.on_menu_state(g.pg(), 0);
    LoadWorldResult no;
    Capture c;
    // numbers out of range: refused at once
    CHECK_FALSE(m.request(req(0, 1), c.done(), &no));
    CHECK(no.code == "bad_request");
    CHECK_FALSE(m.request(req(11, 1), c.done(), &no));
    CHECK_FALSE(m.request(req(1, 17), c.done(), &no));
    CHECK_FALSE(m.request(req(1, 0), c.done(), &no));
    CHECK(c.calls == 0);
    // an empty slot: refused at the first UI frame, nothing posted
    REQUIRE(m.request(req(2, 1), c.done(), &no));
    m.on_ui_frame(g.ui());
    REQUIRE(c.calls == 1);
    CHECK_FALSE(c.last.ok);
    CHECK(c.last.code == "refused");
    CHECK(c.last.error.find("LOCAL world slot 2") != std::string::npos);
    CHECK(g.posts.empty());
    // a character slot that does not exist
    REQUIRE(m.request(req(1, 5), c.done(), &no));
    m.on_ui_frame(g.ui());
    REQUIRE(c.calls == 2);
    CHECK(c.last.error.find("LOCAL character slot 5") != std::string::npos);
    // the name the request expects is not that character's
    REQUIRE(m.request(req(1, 1, "Character 1"), c.done(), &no));
    m.on_ui_frame(g.ui());
    REQUIRE(c.calls == 3);
    CHECK(c.last.code == "refused");
    CHECK(c.last.error.find("'Character 2'") != std::string::npos);
    CHECK(g.posts.empty());
    CHECK_FALSE(m.armed());
}

TEST_CASE("load_world: a slot of the Steam table is never looked at, whatever it holds") {
    FakeGame g;
    g.world(1, 0, kRecordExists, "Steam World");  // only the Steam tables hold saves
    g.character(1, 0, kRecordExists, "Steam Hero");
    MenuStart m(g.deps());
    m.on_menu_state(g.pg(), 0);
    LoadWorldResult no;
    Capture c;
    REQUIRE(m.request(req(1, 1), c.done(), &no));
    m.on_ui_frame(g.ui());
    REQUIRE(c.calls == 1);
    CHECK(c.last.code == "refused");
    CHECK(g.posts.empty());
}

TEST_CASE("load_world: record states 2, 3 and 4 are saves; 0, 1, 5, 6 and 7 are not") {
    for (uint8_t state = 0; state < 10; ++state) {
        CAPTURE(int(state));
        const bool exists = state == 2 || state == 3 || state == 4;
        for (int what = 0; what < 2; ++what) {  // 0: the world's record, 1: the character's
            CAPTURE(what);
            FakeGame g;
            standard_saves(g);
            if (what == 0) g.save2[g.lay.world_records] = state;
            else g.save2[g.lay.character_records] = state;
            MenuStart m(g.deps());
            m.on_menu_state(g.pg(), 0);
            Capture c;
            LoadWorldResult no;
            REQUIRE(m.request(req(), c.done(), &no));
            m.on_ui_frame(g.ui());
            if (exists) {
                CHECK(c.calls == 0);
                CHECK(g.posts.size() == 2);
            } else {
                REQUIRE(c.calls == 1);
                CHECK(c.last.code == "refused");
                CHECK(g.posts.empty());
            }
        }
    }
}

TEST_CASE("load_world: one at a time; not while a world runs") {
    FakeGame g;
    standard_saves(g);
    MenuStart m(g.deps());
    m.on_menu_state(g.pg(), 0);
    LoadWorldResult no;
    Capture c, d;
    REQUIRE(m.request(req(), c.done(), &no));
    CHECK(m.busy());
    CHECK_FALSE(m.request(req(), d.done(), &no));
    CHECK(no.code == "busy");
    FakeGame g2;
    standard_saves(g2);
    g2.any_running = true;  // in a game (or someone else's)
    MenuStart m2(g2.deps());
    m2.on_menu_state(g2.pg(), 0);
    Capture e;
    REQUIRE(m2.request(req(), e.done(), &no));
    m2.on_ui_frame(g2.ui());
    REQUIRE(e.calls == 1);
    CHECK(e.last.code == "unavailable");
    CHECK(e.last.error.find("not at the main menu") != std::string::npos);
    CHECK(g2.posts.empty());
}

TEST_CASE("load_world: waits for the main menu and the save lists, then times out naming what it waited for") {
    FakeGame g;
    standard_saves(g);
    g.save2[g.lay.world_list_state] = 1;  // still loading
    MenuStart m(g.deps());
    LoadWorldResult no;
    Capture c;
    REQUIRE(m.request(req(), c.done(), &no));
    m.on_ui_frame(g.ui());  // no main menu yet (the game is still starting): waits
    CHECK(c.calls == 0);
    m.on_menu_state(g.pg(), 0);
    m.on_ui_frame(g.ui());  // the menu is up, the lists are not: waits
    CHECK(c.calls == 0);
    CHECK(g.posts.empty());
    g.now += 60001;
    m.on_ui_frame(g.ui());
    REQUIRE(c.calls == 1);
    CHECK(c.last.code == "timeout");
    CHECK(c.last.error.find("save lists") != std::string::npos);
    CHECK(g.posts.empty());
    CHECK_FALSE(m.armed());  // a timeout before the start leaves no guard behind
    CHECK_FALSE(m.busy());
}

TEST_CASE("load_world: poll ends a request whose time is up even when no UI frame runs") {
    FakeGame g;
    standard_saves(g);
    MenuStart m(g.deps());
    LoadWorldResult no;
    Capture c;
    REQUIRE(m.request(req(), c.done(), &no));
    m.poll();
    CHECK(c.calls == 0);
    g.now += 60001;
    m.poll();
    REQUIRE(c.calls == 1);
    CHECK(c.last.code == "timeout");
    CHECK(c.last.error.find("main menu") != std::string::npos);
    CHECK_FALSE(m.busy());
}

TEST_CASE("load_world: the selection that never shows (the game ignored it) ends the request") {
    FakeGame g;
    standard_saves(g);
    MenuStart m(g.deps());
    m.on_menu_state(g.pg(), 0);
    LoadWorldResult no;
    Capture c;
    REQUIRE(m.request(req(), c.done(), &no));
    m.on_ui_frame(g.ui());
    REQUIRE(g.posts.size() == 2);
    g.now += MenuStart::kSelectMs + 1;  // no dispatch: the selection never shows
    m.on_ui_frame(g.ui());
    REQUIRE(c.calls == 1);
    CHECK(c.last.code == "unavailable");
    CHECK(c.last.error.find("did not take the selection") != std::string::npos);
    CHECK(g.posts.size() == 2);  // never started
    CHECK_FALSE(m.armed());
}

TEST_CASE("load_world: frame B never starts when the selection shows a Steam character (the user clicked one)") {
    FakeGame g;
    standard_saves(g);
    MenuStart m(g.deps());
    m.on_menu_state(g.pg(), 0);
    LoadWorldResult no;
    Capture c;
    REQUIRE(m.request(req(), c.done(), &no));
    m.on_ui_frame(g.ui());
    g.dispatch();
    g.set16(g.save2, g.lay.selected_character, 0x0101);  // Steam character 1 selected meanwhile
    g.now += MenuStart::kSelectMs + 1;
    m.on_ui_frame(g.ui());
    REQUIRE(c.calls == 1);
    CHECK_FALSE(c.last.ok);
    CHECK(g.posts.size() == 2);  // no session area, no start
}

TEST_CASE("frame B: a selection with another world, another slot to load or an adventure never starts") {
    for (int which = 0; which < 3; ++which) {
        CAPTURE(which);
        FakeGame g;
        standard_saves(g);
        MenuStart m(g.deps());
        m.on_menu_state(g.pg(), 0);
        Capture c;
        LoadWorldResult no;
        REQUIRE(m.request(req(), c.done(), &no));
        m.on_ui_frame(g.ui());
        g.dispatch();
        if (which == 0) g.set16(g.save2, g.lay.selected_world, 0x0002);
        if (which == 1) g.set16(g.app, g.lay.play_slot, 0x0002);
        if (which == 2) g.app[g.lay.adventure] = 1;
        m.on_ui_frame(g.ui());
        CHECK(g.posts.size() == 2);
        g.now += MenuStart::kSelectMs + 1;
        m.on_ui_frame(g.ui());
        REQUIRE(c.calls == 1);
        CHECK(c.last.error.find("did not take the selection") != std::string::npos);
        CHECK(g.posts.size() == 2);
        CHECK_FALSE(m.armed());
    }
    // an adventure byte that cannot be read counts as an adventure
    FakeGame g;
    standard_saves(g);
    MenuStart m(g.deps());
    m.on_menu_state(g.pg(), 0);
    Capture c;
    LoadWorldResult no;
    REQUIRE(m.request(req(), c.done(), &no));
    m.on_ui_frame(g.ui());
    g.dispatch();
    g.unreadable = {reinterpret_cast<uintptr_t>(g.app.data()) + g.lay.adventure};
    m.on_ui_frame(g.ui());
    CHECK(g.posts.size() == 2);
    g.unreadable.clear();
    m.on_ui_frame(g.ui());
    CHECK(g.posts.size() == 4);
}

TEST_CASE("load_world guard: it does nothing outside a load started here, even with a Steam character selected") {
    FakeGame g;
    standard_saves(g);
    MenuStart m(g.deps());
    m.on_menu_state(g.pg(), 0);
    g.set16(g.save2, g.lay.selected_character, 0x0101);  // the user plays their Steam character
    g.set16(g.app, g.lay.play_slot, 0x0101);
    uint8_t result[16] = {};
    CHECK_FALSE(m.guard(result, g.s2()));
    CHECK(result[0] == 0);  // untouched: the game decides
}

TEST_CASE("load_world guard: during a load a Steam character or world, another slot or another name becomes 'No Character selected'") {
    FakeGame g;
    standard_saves(g);
    g.character(0, 1, kRecordExists, "Other Hero");
    MenuStart m(g.deps());
    m.on_menu_state(g.pg(), 0);
    LoadWorldResult no;
    Capture c;
    REQUIRE(m.request(req(1, 1, "Character 2"), c.done(), &no));
    m.on_ui_frame(g.ui());
    g.dispatch();
    m.on_ui_frame(g.ui());  // started
    REQUIRE(m.armed());
    uint8_t ok[16] = {};
    CHECK_FALSE(m.guard(ok, g.s2()));  // the LOCAL pair: left alone
    CHECK(ok[0] == 0);
    g.set16(g.save2, g.lay.selected_character, 0x0101);  // a Steam character slipped in
    uint8_t r1[16] = {};
    CHECK(m.guard(r1, g.s2()));
    CHECK(r1[0] == kNoCharacterSelected);
    CHECK(r1[0] == 0x1F);
    g.set16(g.save2, g.lay.selected_character, 0x0001);
    g.set16(g.app, g.lay.play_slot, 0x0101);  // the world to load is Steam storage
    uint8_t r2[16] = {};
    CHECK(m.guard(r2, g.s2()));
    CHECK(r2[0] == kNoCharacterSelected);
    g.set16(g.app, g.lay.play_slot, 0x0001);
    g.set16(g.save2, g.lay.selected_character, 0x0002);  // a click on another LOCAL character slipped in
    uint8_t r3[16] = {};
    CHECK(m.guard(r3, g.s2()));
    CHECK(r3[0] == kNoCharacterSelected);
    g.set16(g.save2, g.lay.selected_character, 0x0001);
    g.character(0, 0, kRecordExists, "Somebody Else");  // the name check
    uint8_t r4[16] = {};
    CHECK(m.guard(r4, g.s2()));
    CHECK(r4[0] == kNoCharacterSelected);
    // the game then goes back to the main menu: the request ends as refused, the guard turns off
    m.on_menu_state(g.pg(), 2);
    m.on_menu_state(g.pg(), 0);
    m.on_ui_frame(g.ui());
    REQUIRE(c.calls == 1);
    CHECK(c.last.code == "refused");
    CHECK(c.last.error.find("guard") != std::string::npos);
    CHECK_FALSE(m.armed());
    uint8_t after[16] = {};
    g.set16(g.save2, g.lay.selected_character, 0x0101);
    CHECK_FALSE(m.guard(after, g.s2()));
    CHECK(after[0] == 0);
}

TEST_CASE("load_world guard: memory it cannot read is a refusal, never a pass") {
    FakeGame g;
    standard_saves(g);
    MenuStart m(g.deps());
    m.on_menu_state(g.pg(), 0);
    LoadWorldResult no;
    Capture c;
    REQUIRE(m.request(req(1, 1, "Character 2"), c.done(), &no));
    m.on_ui_frame(g.ui());
    g.dispatch();
    m.on_ui_frame(g.ui());
    REQUIRE(m.armed());
    uint8_t ok[16] = {};
    CHECK_FALSE(m.guard(ok, g.s2()));
    g.unreadable = {g.s2() + g.lay.selected_character + kSlotStorageByte};
    uint8_t r1[16] = {};
    CHECK(m.guard(r1, g.s2()));
    CHECK(r1[0] == kNoCharacterSelected);
    g.unreadable = {reinterpret_cast<uintptr_t>(g.app.data()) + g.lay.play_slot + kSlotStorageByte};
    uint8_t r2[16] = {};
    CHECK(m.guard(r2, g.s2()));
    g.unreadable = {g.s2() + g.lay.selected_character};
    uint8_t r3[16] = {};
    CHECK(m.guard(r3, g.s2()));
    g.unreadable = {g.s2() + g.lay.character_records + g.lay.character_record_name};  // the name cannot be read
    uint8_t r4[16] = {};
    CHECK(m.guard(r4, g.s2()));
    uint8_t* null_result = nullptr;
    CHECK_FALSE(m.guard(null_result, g.s2()));
    CHECK(m.guard(ok, 0));
    CHECK(ok[0] == kNoCharacterSelected);
}

TEST_CASE("load_world: unreadable memory never starts anything") {
    FakeGame g;
    standard_saves(g);
    g.unreadable = {g.s2() + g.lay.world_list_state};
    MenuStart m(g.deps());
    m.on_menu_state(g.pg(), 0);
    LoadWorldResult no;
    Capture c;
    REQUIRE(m.request(req(), c.done(), &no));
    m.on_ui_frame(g.ui());
    CHECK(g.posts.empty());
    CHECK_FALSE(m.armed());
    g.now += 60001;
    m.on_ui_frame(g.ui());
    REQUIRE(c.calls == 1);
    CHECK(c.last.code == "timeout");
    CHECK(c.last.error.find("save lists") != std::string::npos);
    // the game app unreadable in frame A
    FakeGame g2;
    standard_saves(g2);
    g2.unreadable = {reinterpret_cast<uintptr_t>(g2.app.data()) + g2.lay.mode};
    MenuStart m2(g2.deps());
    m2.on_menu_state(g2.pg(), 0);
    Capture c2;
    REQUIRE(m2.request(req(), c2.done(), &no));
    m2.on_ui_frame(g2.ui());
    CHECK(g2.posts.empty());
    g2.now += 60001;
    m2.on_ui_frame(g2.ui());
    REQUIRE(c2.calls == 1);
    CHECK(c2.last.error.find("session mode") != std::string::npos);
}

TEST_CASE("load_world: back at the main menu after start without the guard: the game refused it") {
    FakeGame g;
    standard_saves(g);
    MenuStart m(g.deps());
    m.on_menu_state(g.pg(), 0);
    LoadWorldResult no;
    Capture c;
    REQUIRE(m.request(req(), c.done(), &no));
    m.on_ui_frame(g.ui());
    g.dispatch();
    m.on_ui_frame(g.ui());
    m.on_menu_state(g.pg(), 2);
    m.on_menu_state(g.pg(), 0);
    m.on_ui_frame(g.ui());
    REQUIRE(c.calls == 1);
    CHECK(c.last.code == "unavailable");
    CHECK(c.last.error.find("back to the main menu") != std::string::npos);
}

TEST_CASE("load_world: a full command queue is retried on the next frame") {
    FakeGame g;
    standard_saves(g);
    MenuStart m(g.deps());
    m.on_menu_state(g.pg(), 0);
    LoadWorldResult no;
    Capture c;
    REQUIRE(m.request(req(), c.done(), &no));
    g.queue_full = true;
    m.on_ui_frame(g.ui());
    CHECK(g.posts.empty());
    CHECK_FALSE(m.armed());
    CHECK(c.calls == 0);
    g.queue_full = false;
    m.on_ui_frame(g.ui());
    CHECK(g.posts.size() == 2);
}

TEST_CASE("load_world: another pregame state (Start Play) means the main menu is not active") {
    FakeGame g;
    standard_saves(g);
    MenuStart m(g.deps());
    m.on_menu_state(g.pg(), 0);
    CHECK(m.menu_active());
    m.on_other_state(g.pg(), 3, 1);  // a command in another state: no change
    CHECK(m.menu_active());
    m.on_other_state(g.pg(), 3, 0);  // Start Play entered
    CHECK_FALSE(m.menu_active());
    m.on_menu_state(g.pg(), 1);  // a command for the main menu: it is up
    CHECK(m.menu_active());
    MenuStart late(g.deps());  // hooks that came after the menu was entered learn the pregame from any call
    late.on_other_state(g.pg(), 0, 1);
    CHECK(late.game_app() == reinterpret_cast<uintptr_t>(g.app.data()));
}

TEST_CASE("load_world guard: a timeout after Start was posted leaves the guard armed until the game is back in the main menu") {
    FakeGame g;
    standard_saves(g);
    MenuStart m(g.deps());
    m.on_menu_state(g.pg(), 0);
    Capture c;
    started(g, m, c, 10000);
    g.now += 10001;
    m.poll();  // the request's own timeout (the start is still in the game's queue)
    REQUIRE(c.calls == 1);
    CHECK(c.last.code == "timeout");
    CHECK(m.armed());  // the start can still come: the guard stays
    m.on_menu_state(g.pg(), 1);  // the game dispatches our start command in the main menu: not a way back
    CHECK(m.armed());
    m.on_menu_state(g.pg(), 2);
    m.on_other_state(g.pg(), 3, 0);  // Start Play
    g.set16(g.save2, g.lay.selected_character, 0x0101);  // a Steam character slipped in
    uint8_t r[16] = {};
    CHECK(m.guard(r, g.s2()));  // still refused after the timeout
    CHECK(r[0] == kNoCharacterSelected);
    m.on_other_state(g.pg(), 3, 2);
    m.on_menu_state(g.pg(), 0);  // back in the main menu
    CHECK_FALSE(m.armed());
    uint8_t after[16] = {};
    CHECK_FALSE(m.guard(after, g.s2()));
}

TEST_CASE("load_world guard: after a timeout the guard also turns off when the world runs, and at the latest 60 s after the start") {
    FakeGame g;
    standard_saves(g);
    MenuStart m(g.deps());
    m.on_menu_state(g.pg(), 0);
    Capture c;
    started(g, m, c, 5000);
    g.now += 5001;
    m.poll();
    REQUIRE(c.calls == 1);
    REQUIRE(m.armed());
    g.server_running = g.player = true;  // the start went through after all
    m.poll();
    CHECK_FALSE(m.armed());
    FakeGame g2;
    standard_saves(g2);
    MenuStart m2(g2.deps());
    m2.on_menu_state(g2.pg(), 0);
    Capture c2;
    started(g2, m2, c2, 5000);
    const uint64_t at = g2.now;
    g2.now += 5001;
    m2.on_ui_frame(g2.ui());  // the timeout through the UI frame
    REQUIRE(c2.calls == 1);
    CHECK(m2.armed());
    g2.now = at + MenuStart::kGuardLingerMs - 1;
    m2.on_ui_frame(g2.ui());
    CHECK(m2.armed());
    g2.now = at + MenuStart::kGuardLingerMs + 1;  // the hard cap
    m2.poll();
    CHECK_FALSE(m2.armed());
}

TEST_CASE("load_world guard: a timeout cannot hand a queued Start to another request") {
    FakeGame g;
    standard_saves(g);
    MenuStart m(g.deps());
    g.menu = &m;
    m.on_menu_state(g.pg(), 0);
    Capture c;
    LoadWorldResult no;
    LoadWorldRequest first = req();
    first.test_refuse = true;
    first.timeout_ms = 5000;
    REQUIRE(m.request(first, c.done(), &no));
    m.on_ui_frame(g.ui());
    g.dispatch();
    m.on_ui_frame(g.ui());
    REQUIRE(g.posts.size() == 4);
    g.now += 5001;
    m.poll();
    REQUIRE(m.armed());
    CHECK(m.busy());
    Capture c2;
    CHECK_FALSE(m.request(req(), c2.done(), &no));
    CHECK(no.code == "busy");
    g.dispatch();  // the original test_refuse still applies to this Start
    CHECK(g.refused_starts == 1);
    CHECK_FALSE(g.started);
    CHECK_FALSE(m.armed());
    CHECK(m.request(req(), c2.done(), &no));
}

TEST_CASE("load_world guard: the exact LOCAL selection must still be valid at Start") {
    FakeGame g;
    standard_saves(g);
    MenuStart m(g.deps());
    g.menu = &m;
    m.on_menu_state(g.pg(), 0);
    Capture c;
    started(g, m, c, 5000);
    SUBCASE("another LOCAL world") { g.set16(g.app, g.lay.play_slot, 2); }
    SUBCASE("play slot invalidated") { g.app[g.lay.play_slot_set] = 0; }
    SUBCASE("character invalidated") { g.save2[g.lay.selected_character_valid] = 0; }
    SUBCASE("the game switched to an adventure") { g.app[g.lay.adventure] = 1; }
    g.dispatch();
    CHECK(g.refused_starts == 1);
    CHECK_FALSE(g.started);
}

TEST_CASE("load_world: losing the menu after selection invalidates the request before reading pregame") {
    FakeGame g;
    standard_saves(g);
    auto d = g.deps();
    size_t reads = 0;
    d.read = [&, read = d.read](uintptr_t a, void* out, size_t n) {
        ++reads;
        return a >= 4096 && read(a, out, n);
    };
    MenuStart m(d);
    m.on_menu_state(g.pg(), 0);
    Capture c;
    REQUIRE(m.request(req(), c.done(), nullptr));
    m.on_ui_frame(g.ui());
    g.dispatch();
    m.on_other_state(g.pg(), 3, 0);
    SUBCASE("another state freed pregame") {}
    SUBCASE("the menu reopened before frame B") { m.on_menu_state(g.pg(), 0); }
    reads = 0;
    m.on_ui_frame(g.ui());
    CHECK(reads == 0);
    CHECK(g.posts.size() == 2);
    CHECK(c.calls == 1);
    CHECK(c.last.code == "unavailable");
}

TEST_CASE("load_world: retry a partial Start only as a fresh pair on an empty queue") {
    FakeGame g;
    standard_saves(g);
    auto d = g.deps();
    bool full = true;
    d.start = [&, post = d.start](void* ui) { return full ? MenuStart::Post::Full : post(ui); };
    MenuStart m(d);
    m.on_menu_state(g.pg(), 0);
    Capture c;
    REQUIRE(m.request(req(), c.done(), nullptr));
    g.foreign_queued = 1;
    m.on_ui_frame(g.ui());
    CHECK(g.posts.empty());
    g.foreign_queued = 0;
    m.on_ui_frame(g.ui());
    g.dispatch();
    m.on_ui_frame(g.ui());
    REQUIRE(g.posts.size() == 3);
    g.dispatch();
    full = false;
    g.foreign_queued = 1;
    m.on_ui_frame(g.ui());
    CHECK(g.posts.size() == 3);
    g.foreign_queued = 0;
    m.on_ui_frame(g.ui());
    REQUIRE(g.posts.size() == 5);
    CHECK(g.posts[3].cmd == 0x27);
    CHECK(g.posts[4].cmd == 0x28);
}

TEST_CASE("load_world: hard poster failures end the request without a retry") {
    FakeGame g;
    standard_saves(g);
    auto d = g.deps();
    bool uncertain = false;
    SUBCASE("selection fault") { d.select_world = [](void*, uint16_t) { return MenuStart::Post::Fault; }; }
    SUBCASE("Offline validation failed") { d.session_area = [](void*, uint8_t) { return MenuStart::Post::Refused; }; }
    SUBCASE("Start validation failed") { d.start = [](void*) { return MenuStart::Post::Refused; }; }
    SUBCASE("Start fault") {
        uncertain = true;
        d.start = [](void*) { return MenuStart::Post::Fault; };
    }
    MenuStart m(d);
    m.on_menu_state(g.pg(), 0);
    Capture c;
    REQUIRE(m.request(req(), c.done(), nullptr));
    m.on_ui_frame(g.ui());
    g.dispatch();
    m.on_ui_frame(g.ui());
    CHECK(c.calls == 1);
    CHECK(c.last.code == "unavailable");
    CHECK(m.armed() == uncertain);
    const auto count = g.posts.size();
    g.dispatch();
    m.on_ui_frame(g.ui());
    CHECK(g.posts.size() == count);
}

TEST_CASE("load_world: pipe failure stops further posts and only preserves an outstanding Start guard") {
    FakeGame g;
    standard_saves(g);
    MenuStart m(g.deps());
    m.on_menu_state(g.pg(), 0);
    Capture c;
    bool posted = false;
    SUBCASE("Start already in the queue") {
        started(g, m, c, 5000);
        posted = true;
    }
    SUBCASE("selection in progress") {
        REQUIRE(m.request(req(), c.done(), nullptr));
        m.on_ui_frame(g.ui());
        g.dispatch();
    }
    const auto count = g.posts.size();
    m.stop();
    m.stop();
    CHECK(m.stopped());
    CHECK(m.armed() == posted);
    m.on_ui_frame(g.ui());
    CHECK(g.posts.size() == count);
    LoadWorldResult no;
    CHECK_FALSE(m.request(req(), c.done(), &no));
    CHECK(no.code == "unavailable");
    g.now += MenuStart::kGuardLingerMs + 1;
    m.poll();
    CHECK_FALSE(m.armed());
    CHECK(c.calls == 0);
}

TEST_CASE("load_world guard: the fake game's Start Play runs the guard; the user's Steam select queued with our start is refused") {
    FakeGame g;
    standard_saves(g);
    MenuStart m(g.deps());
    g.menu = &m;
    m.on_menu_state(g.pg(), 0);
    Capture c;
    LoadWorldResult no;
    REQUIRE(m.request(req(1, 1, "Character 2"), c.done(), &no));
    m.on_ui_frame(g.ui());
    g.dispatch();
    m.on_ui_frame(g.ui());  // frame B: offline + start
    REQUIRE(g.posts.size() == 4);
    // the user clicked their Steam character in the same frame: its select lands in the queue before our start
    g.posts.insert(g.posts.begin() + 3, FakeGame::Post{0x11, 0x0101, std::this_thread::get_id(), g.ui()});
    g.dispatch();
    CHECK(g.refused_starts == 1);  // "No Character selected": the game stays in the menu
    CHECK_FALSE(g.started);
    m.on_ui_frame(g.ui());
    REQUIRE(c.calls == 1);
    CHECK(c.last.code == "refused");
    CHECK(c.last.error.find("guard") != std::string::npos);
    CHECK_FALSE(m.armed());
}

TEST_CASE("load_world guard: test_refuse makes the guard refuse even the LOCAL pair (the live check of the refusal path)") {
    FakeGame g;
    standard_saves(g);
    MenuStart m(g.deps());
    g.menu = &m;
    m.on_menu_state(g.pg(), 0);
    Capture c;
    LoadWorldResult no;
    LoadWorldRequest r = req(1, 1, "Character 2");
    r.test_refuse = true;
    REQUIRE(m.request(r, c.done(), &no));
    m.on_ui_frame(g.ui());
    g.dispatch();
    m.on_ui_frame(g.ui());
    g.dispatch();
    CHECK(g.refused_starts == 1);
    m.on_ui_frame(g.ui());
    REQUIRE(c.calls == 1);
    CHECK(c.last.code == "refused");
    CHECK_FALSE(m.armed());
    // a normal load right after works
    REQUIRE(m.request(req(1, 1, "Character 2"), c.done(), &no));
    m.on_ui_frame(g.ui());
    g.dispatch();
    m.on_ui_frame(g.ui());
    g.dispatch();
    CHECK(g.started);
    g.server_running = g.player = true;
    m.on_ui_frame(g.ui());
    REQUIRE(c.calls == 2);
    CHECK(c.last.ok);
}

TEST_CASE("load_world guard: while a request runs only its LOCAL slot may start, even without a name") {
    FakeGame g;
    standard_saves(g);
    g.character(0, 1, kRecordExists, "Other Hero");
    MenuStart m(g.deps());
    g.menu = &m;
    m.on_menu_state(g.pg(), 0);
    Capture c;
    LoadWorldResult no;
    REQUIRE(m.request(req(1, 1, ""), c.done(), &no));
    m.on_ui_frame(g.ui());
    g.dispatch();
    m.on_ui_frame(g.ui());  // offline + start posted
    REQUIRE(g.posts.size() == 4);
    g.set16(g.save2, g.lay.selected_character, 0x0002);  // a click on another LOCAL character slot slipped in
    g.dispatch();
    CHECK(g.refused_starts == 1);
    CHECK_FALSE(g.started);
}

TEST_CASE("load_world: the game app is kept for the process; the pregame is forgotten when Start Play begins") {
    FakeGame g;
    standard_saves(g);
    MenuStart m(g.deps());
    m.on_menu_state(g.pg(), 0);
    const uintptr_t app = reinterpret_cast<uintptr_t>(g.app.data());
    CHECK(m.game_app() == app);
    m.on_other_state(g.pg(), 3, 0);  // Start Play: the pregame object is destroyed once it succeeds
    std::memset(g.pregame, 0xEE, sizeof g.pregame);  // freed memory
    CHECK(m.game_app() == app);
    g.put_name(g.app, g.lay.session_name, "My World 1");
    CHECK(m.session_world_name() == std::optional<std::string>("My World 1"));
    // a request now waits for the main menu (it does not read the freed pregame)
    Capture c;
    LoadWorldResult no;
    REQUIRE(m.request(req(), c.done(), &no));
    m.on_ui_frame(g.ui());
    CHECK(c.calls == 0);
    CHECK(g.posts.empty());
}

TEST_CASE("load_world: frame B posts the start only in the main menu, in Lobby mode, with no world and an empty command queue") {
    auto at_frame_b = [](FakeGame& g, MenuStart& m, Capture& c) {
        LoadWorldResult no;
        REQUIRE(m.request(req(), c.done(), &no));
        m.on_ui_frame(g.ui());
        g.dispatch();
    };
    {  // a command someone else queued waits in the queue: nothing of ours until it is run
        FakeGame g;
        standard_saves(g);
        MenuStart m(g.deps());
        m.on_menu_state(g.pg(), 0);
        Capture c;
        at_frame_b(g, m, c);
        g.foreign_queued = 1;  // the menu's own click waits in the queue
        m.on_ui_frame(g.ui());
        CHECK(g.posts.size() == 2);  // waits
        g.now += 60001;
        m.on_ui_frame(g.ui());
        REQUIRE(c.calls == 1);  // the timeout names it
        CHECK(c.last.code == "timeout");
        CHECK(c.last.error.find("command queue") != std::string::npos);
        CHECK(g.posts.size() == 2);
    }
    {
        FakeGame g;
        standard_saves(g);
        MenuStart m(g.deps());
        m.on_menu_state(g.pg(), 0);
        Capture c;
        at_frame_b(g, m, c);
        g.foreign_queued = 1;
        m.on_ui_frame(g.ui());
        CHECK(g.posts.size() == 2);
        g.foreign_queued = 0;
        m.on_ui_frame(g.ui());
        CHECK(g.posts.size() == 4);
    }
    {  // a queue that cannot be read counts as not empty
        FakeGame g;
        standard_saves(g);
        MenuStart m(g.deps());
        m.on_menu_state(g.pg(), 0);
        Capture c;
        at_frame_b(g, m, c);
        g.queue_unreadable = true;
        m.on_ui_frame(g.ui());
        CHECK(g.posts.size() == 2);
        m.on_ui_frame(nullptr);  // no UI context: nothing
        CHECK(g.posts.size() == 2);
    }
    {
        FakeGame g;
        standard_saves(g);
        MenuStart m(g.deps());
        m.on_menu_state(g.pg(), 0);
        Capture c;
        at_frame_b(g, m, c);
        m.on_menu_state(g.pg(), 2);  // the menu was left meanwhile
        m.on_ui_frame(g.ui());
        REQUIRE(c.calls == 1);
        CHECK(c.last.code == "unavailable");
        CHECK(g.posts.size() == 2);
    }
    {
        FakeGame g;
        standard_saves(g);
        MenuStart m(g.deps());
        m.on_menu_state(g.pg(), 0);
        Capture c;
        at_frame_b(g, m, c);
        g.set32(g.app, g.lay.mode, 2);  // Host_Online
        m.on_ui_frame(g.ui());
        REQUIRE(c.calls == 1);
        CHECK(c.last.error.find("mode") != std::string::npos);
        CHECK(g.posts.size() == 2);
    }
    {
        FakeGame g;
        standard_saves(g);
        MenuStart m(g.deps());
        m.on_menu_state(g.pg(), 0);
        Capture c;
        at_frame_b(g, m, c);
        g.any_running = true;
        m.on_ui_frame(g.ui());
        REQUIRE(c.calls == 1);
        CHECK(c.last.error.find("a world is running") != std::string::npos);
        CHECK(g.posts.size() == 2);
    }
}

TEST_CASE("frame A: a session mode other than Lobby waits, and the timeout names it") {
    FakeGame g;
    standard_saves(g);
    g.set32(g.app, g.lay.mode, 1);  // Host_Offline
    MenuStart m(g.deps());
    m.on_menu_state(g.pg(), 0);
    Capture c;
    LoadWorldResult no;
    REQUIRE(m.request(req(), c.done(), &no));
    m.on_ui_frame(g.ui());
    CHECK(g.posts.empty());
    g.now += 60001;
    m.on_ui_frame(g.ui());
    REQUIRE(c.calls == 1);
    CHECK(c.last.code == "timeout");
    CHECK(c.last.error.find("session mode") != std::string::npos);
}

TEST_CASE("character: the selection the pregame state hook last saw; unknown before and when it cannot be read") {
    FakeGame g;
    standard_saves(g);
    MenuStart m(g.deps());
    CharacterSelection c = m.character();
    CHECK(c.storage == "unknown");  // nothing seen yet
    CHECK_FALSE(c.slot.has_value());
    CHECK_FALSE(c.name.has_value());
    g.set16(g.save2, g.lay.selected_character, 0x0001);  // LOCAL character slot 1
    g.save2[g.lay.selected_character_valid] = 1;
    m.note_character(g.pg());
    c = m.character();
    CHECK(c.storage == "local");
    REQUIRE(c.slot.has_value());
    CHECK(*c.slot == 1);
    REQUIRE(c.name.has_value());
    CHECK(*c.name == "Character 2");
    m.note_character(nullptr);  // a world runs: no pregame, the snapshot stays
    CHECK(m.character().storage == "local");
    g.set16(g.save2, g.lay.selected_character, 0x0101);  // the user's Steam character, slot 1
    m.note_character(g.pg());
    c = m.character();
    CHECK(c.storage == "steam");
    REQUIRE(c.slot.has_value());
    CHECK(*c.slot == 1);
    REQUIRE(c.name.has_value());
    CHECK(*c.name == "Steam Hero");  // the name from the Steam table, not the LOCAL one
}

TEST_CASE("character: no valid selection, a storage or slot the layout does not know, or unreadable memory: unknown") {
    FakeGame g;
    standard_saves(g);
    MenuStart m(g.deps());
    auto seen = [&](uint16_t slot, uint8_t valid) {
        g.set16(g.save2, g.lay.selected_character, slot);
        g.save2[g.lay.selected_character_valid] = valid;
        m.note_character(g.pg());
        return m.character();
    };
    CHECK(seen(0x0001, 1).storage == "local");
    CHECK(seen(0x0001, 0).storage == "unknown");  // not selected (the valid byte)
    CHECK(seen(0x0201, 1).storage == "unknown");  // storage 2: not a storage the game has
    CHECK(seen(0x0000, 1).storage == "unknown");  // no slot
    CHECK(seen(0x0011, 1).storage == "unknown");  // slot 17: there are 16
    CharacterSelection c = seen(0x0002, 1);       // LOCAL slot 2 exists in the selection but has no record name
    CHECK(c.storage == "local");
    REQUIRE(c.slot.has_value());
    CHECK(*c.slot == 2);
    CHECK_FALSE(c.name.has_value());
    // memory that cannot be read: unknown, never the last value
    seen(0x0001, 1);
    g.unreadable = {g.s2() + g.lay.selected_character};
    MenuStart m2(g.deps());
    m2.note_character(g.pg());
    CHECK(m2.character().storage == "unknown");
}

TEST_CASE("menu commands: each command a pregame state gets is logged by its number only, never its bytes") {
    FakeGame g;
    MenuStart m(g.deps());
    const char* secret = "Sekret-pw-123";
    uint8_t cmd[24] = {0x2b, 0, 0, 0, 0x11, 0x22, 0x33, 0x44};
    std::memcpy(cmd + 8, secret, std::strlen(secret));
    m.note_command(2, cmd);
    REQUIRE_FALSE(g.log.empty());
    CHECK(g.log.back() == "menu command: state 2, 0x2b");
    const size_t n = g.log.size();
    m.note_command(2, nullptr);  // no command: nothing
    CHECK(g.log.size() == n);
    for (const auto& l : g.log) CHECK(l.find("Sekret") == std::string::npos);
}
