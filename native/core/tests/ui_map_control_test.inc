// SPDX-License-Identifier: MIT
// Host tests of kiln.map v2 (GitHub issue 178): the map's screen state and its control (close with the game's own close,
// open with toggleHudScreen, the menu's tab switch), included by ui_map_test.cpp. The game's HUD menu is faked as the
// mids kiln.hooks would call in one UI frame: the menu's tab read (rcx = the tab), the map menu's draw when the tab is
// the map's, the menu's close decision (bl), then GameUiFrame's insertion point; the screen stack is kiln.ui's screen
// (the HUD screen byte) and kiln.types' HudScreenType values; the mouse is GetAsyncKeyState's. Centre and zoom
// (map-178-center): the map's own focus is a fake that records its call and stamps the view's glide time as the game's
// does; the view block carries the zoom steps, the step index behind a pointer and the zoom's fields of a measured build.

namespace ctl {
// the game's HUD screen values (kiln.types by name, as on 26430625: InGame 1, InGameMenu 4, Map 5) and a chest's
constexpr uint8_t kInGame = 1, kMenu = 4, kMap = 5, kChest = 22;
// the menu's tab numbers (sigdb captures of the tab keys, as on all three measured clients)
constexpr uint64_t kTabMap = 1, kTabJournal = 2, kTabCrafting = 3, kTabInventory = 4, kTabCharacter = 5, kTabSkills = 6;

uint32_t ui_thread = 77, this_thread = 77;
std::set<uint32_t> held;  // virtual keys down
struct Toggle {
    uintptr_t fn, ctx;
    uint8_t type;
};
std::vector<Toggle> toggles;
bool toggle_faults = false;
std::map<std::string, int64_t> huds = {{"InGame", kInGame}, {"InGameMenu", kMenu}, {"Map", kMap}};
std::set<std::string> unqualified;
uintptr_t ui_app_ctx = 0x5150;  // what the UiApp global holds while a frame runs
uintptr_t ui_app = 0;           // the global itself (its address is the symbol)

struct Ended {
    KilnMapResult r;
    void* user;
};
std::vector<Ended> ended;
void KILN_CALL on_done(const KilnMapResult* r, void* user) { ended.push_back({*r, user}); }

// the map's own focus (ui/MapViewFocus): its calls, and the UI time it stamps into the view (map/view.focus_time)
struct Focus {
    uintptr_t fn, view;
    float x, y;
    bool cursor;
};
std::vector<Focus> focuses;
bool focus_faults = false;
constexpr int64_t kUiNow = 777777;
// the zoom's fields of the measured clients (27054636 / 27063612; 26430625's are the old_layout() ones)
struct ZoomLayout {
    int64_t focus_time = 0x1a0, step_count = 0x54, steps = 0x40, index = 0x230, mode = 0x228, from = 0x210, time = 8;
};
ZoomLayout zl;
uint64_t zoom_index = 1;  // GameUiData's step index the view points at

void install() {
    Env& e = env();
    e.thread_id = [] { return this_thread; };
    e.key_down = [](uint32_t vk) { return held.count(vk) != 0; };
    e.write = [](uintptr_t dst, const void* src, size_t n) {
        if (!dst) return false;
        std::memcpy(reinterpret_cast<void*>(dst), src, n);
        return true;
    };
    e.qualified = [](const char* f, std::string* why) {
        if (unqualified.count(f)) {
            if (why) *why = std::string(f) + " is measured on game builds 26430625, 27054636, 27063612 only";
            return false;
        }
        return true;
    };
    e.hud_value = [](const char* name) -> int64_t {
        const auto it = huds.find(name);
        return it == huds.end() ? -1 : it->second;
    };
    e.call_map_toggle = [](uintptr_t fn, uintptr_t ctx, uint8_t type) {
        if (toggle_faults) return false;
        toggles.push_back({fn, ctx, type});
        return true;
    };
    e.call_map_done = [](KilnMapDoneFn fn, const KilnMapResult* r, void* user) {
        fn(r, user);
        return true;
    };
    e.call_map_focus = [](uintptr_t fn, uintptr_t view, const float* point, bool cursor) {
        if (focus_faults) return false;
        focuses.push_back({fn, view, point[0], point[1], cursor});
        std::memcpy(reinterpret_cast<void*>(view + zl.focus_time), &kUiNow, sizeof kUiNow);
        return true;
    };
}

// The fake view block's zoom: the scales (descending, as the game's buttons step them: index 0 the closest), the count
// byte, the pointer to the step index, the mode byte (0: the wheel's), a zoom animation long done.
void zoom_view(FakeGame& g, uint8_t count = 4) {
    const float steps[4] = {4.0f, 2.0f, 1.0f, 0.5f};
    std::memset(g.view + zl.steps, 0, 20);
    std::memcpy(g.view + zl.steps, steps, sizeof steps);
    g.view[zl.step_count] = count;
    const uintptr_t p = reinterpret_cast<uintptr_t>(&zoom_index);
    std::memcpy(g.view + zl.index, &p, sizeof p);
    g.view[zl.mode] = 0;
    FakeGame::put(g.view, static_cast<size_t>(zl.from), 9.0f);
    FakeGame::put(g.view, static_cast<size_t>(zl.time), int64_t{5});
    FakeGame::put(g.view, static_cast<size_t>(zl.focus_time), int64_t{0});
}

// the measured clients: kiln.map v1's names plus the control's sites, tabs and features
void measured() {
    fake::measured();
    fake::rows.insert({"map.close", "map.tabs", "map.open"});
    fake::symbols["ui/HudMenuCloseTest"] = 0x4000;
    fake::symbols["ui/HudMenuTabRead"] = 0x5000;
    fake::symbols["ui/ConfirmFrameInsert"] = 0x6000;
    fake::symbols["ui/ConfirmUiApp"] = reinterpret_cast<uintptr_t>(&ui_app);
    fake::symbols["ui/EntityScreenToggle"] = 0x7000;
    fake::constants["map/menu.tab_last"] = 6;
    fake::constants["map/tab.none"] = 7;
    fake::constants["map/tab.map"] = kTabMap;
    fake::constants["map/tab.journal"] = kTabJournal;
    fake::constants["map/tab.crafting"] = kTabCrafting;
    fake::constants["map/tab.inventory"] = kTabInventory;
    fake::constants["map/tab.character"] = kTabCharacter;
    fake::constants["map/tab.skills"] = kTabSkills;
    fake::rows.insert({"map.center", "map.zoom"});
    fake::symbols["ui/MapViewFocus"] = 0x8000;
    fake::constants["map/view.focus_time"] = zl.focus_time;
    fake::constants["map/view.step_count"] = zl.step_count;
    fake::constants["map/view.steps"] = zl.steps;
    fake::constants["map/view.zoom_index"] = zl.index;
    fake::constants["map/view.zoom_mode"] = zl.mode;
    fake::constants["map/view.zoom_from"] = zl.from;
    fake::constants["map/view.zoom_time"] = zl.time;
    // A small fake of kiln.ui's existing current-HUD pointer chain, separate from its last completed-frame snapshot.
    fake::constants["ui/sys.data"] = 0x70;
    fake::constants["ui/state.ui_state"] = 0;
    fake::constants["ui/state.play"] = 8;
    fake::constants["ui/play.hud_screen"] = 0;
    // map.hover (ge-map-bits): the hit test's site, the map screen's tooltip entry and the list entry's fields, as on all
    // three measured clients
    fake::rows.insert("map.hover");
    fake::symbols["ui/MapHoverRead"] = 0x9000;
    fake::constants["map/screen.tooltip"] = 0x28;
    fake::constants["markers/entry.position"] = 0x10;
    fake::constants["markers/entry.z"] = 0x20;
    fake::constants["markers/entry.type"] = 0x30;
    fake::constants["markers/entry.tag"] = 8;
    fake::constants["map/entry.loca"] = 0x38;
    unqualified.clear();
}

KilnMidFn mid_at(uintptr_t target) {
    for (auto& m : fake::mids)
        if (m.target == target) return m.fn;
    return nullptr;
}

// The HUD menu reads its tab (the mid at ui/HudMenuTabRead, rcx = the tab's u64): the game does it before the map menu
// draws the map, for the M map and the menu's map tab alike (docs/re/map.md section 9).
void tab_read(uint64_t* tab) {
    if (KilnMidFn m = mid_at(0x5000)) {
        KilnRegisters r{};
        r.rcx = reinterpret_cast<uintptr_t>(tab);
        m(&r, nullptr);
    }
}
// For the other suites' fakes of the M map: the menu reads the map's tab, then they draw the map.
uint64_t g_map_tab_slot = kTabMap;
void read_map_tab() {
    g_map_tab_slot = kTabMap;
    tab_read(&g_map_tab_slot);
}

// A mod's HUD minimap (kiln#282: The Worst Map Mod through kiln-greeneye): it calls the game's map canvas draw itself,
// with its own scope (a small box on the HUD) and view block, outside the map screen.
struct Minimap {
    alignas(16) uint8_t node[0x200] = {};
    alignas(16) uint8_t scope[0x30] = {};
    alignas(16) uint8_t view[0x270] = {};
    Minimap() {
        FakeGame::put(scope, 8, reinterpret_cast<uintptr_t>(node));
        const float r[4] = {1700, 40, 200, 200};
        std::memcpy(node + 0x114, r, sizeof r);
        FakeGame::put(view, 0x10, 0.02f);
        FakeGame::put(view, 0x38, 10240.0f);
        FakeGame::put(view, 0x3c, 10240.0f);
    }
    void draw() {
        if (DrawHook d = draw_hook()) d(scope, view);
    }
};
Minimap g_minimap;

// The game's UI in one frame. hud: the HUD screen byte (kiln.ui's screen of this frame); menu: the tabbed menu draws
// (tab is its tab: the map draws when it is the map's); bl: the menu's own close decision; insertion: GameUiFrame's
// insertion point runs (UiApp published); minimap: a mod's HUD minimap draws the game's map canvas before the menu,
// minimap_late: after the menu's close decision.
struct Ui {
    uint8_t hud = kInGame;
    bool menu = false;
    uint64_t tab = kTabInventory;
    bool bl = false;
    bool decision = true;  // the menu reaches its close decision this frame
    uint64_t rbx_after = 0;
    bool insertion = true;
    bool minimap = false;
    bool minimap_late = false;
};
Ui g_ui;
uint64_t g_frame = 100;

void inner(void*, void*) {
    ++fake::frame_calls;
    if (g_ui.minimap) g_minimap.draw();
    if (g_ui.menu) {
        tab_read(&g_ui.tab);
        if (g_ui.tab == kTabMap) {
            if (KilnMidFn m = clip_mid()) {
                KilnRegisters r{};
                r.rsp = reinterpret_cast<uintptr_t>(g_game->stack);
                m(&r, nullptr);
            }
            if (DrawHook d = draw_hook()) d(g_game->scope_scaled, g_game->view);
        }
        if (g_ui.decision)
            if (KilnMidFn m = mid_at(0x4000)) {
                KilnRegisters r{};
                r.rbx = 0x1234500 | (g_ui.bl ? 1 : 0);
                m(&r, nullptr);
                g_ui.rbx_after = r.rbx;
            }
    }
    if (g_ui.minimap_late) g_minimap.draw();
    if (g_ui.insertion)
        if (KilnMidFn m = mid_at(0x6000)) {
            ui_app = ui_app_ctx;
            KilnRegisters r{};
            m(&r, nullptr);
            ui_app = 0;
        }
    // kiln.ui publishes the HUD only after the game's frame returns, before kiln.map's outer frame link.
    fake::screen.hud_screen = g_ui.hud;
}

void frame(FakeGame& g) {
    g_game = &g;
    fake::screen.frame = ++g_frame;
    fake::screen.ui_thread = ui_thread;
    // static: the chain stays valid after the frame (another suite's frame on the same FakeGame may read it)
    alignas(8) static uint8_t state[16], play[8];
    static uintptr_t data;
    std::memset(state, 0, sizeof state);
    std::memset(play, 0, sizeof play);
    data = reinterpret_cast<uintptr_t>(state);
    FakeGame::put(g.sys, 0x80, reinterpret_cast<uintptr_t>(&data));  // sys10 + ui/sys.data
    state[0] = static_cast<uint8_t>(fake::screen.ui_state);
    FakeGame::put(state, 8, reinterpret_cast<uintptr_t>(play));
    play[0] = g_ui.hud;
    for (auto& r : fake::raws)
        if (r.target == 0x1000) *r.original = reinterpret_cast<void*>(&inner);
    frame_hook()(g.sys10(), nullptr);
}

KilnMapState state_now(KilnResult* rc = nullptr) {
    KilnMapState s{};
    s.size = sizeof s;
    const KilnResult r = map_table()->state(&s);
    if (rc) *rc = r;
    return s;
}

KilnResult ask(uint32_t op, uint64_t* id, uint64_t generation = 0, uint32_t screen = 0, uint32_t tab = 0,
               uint64_t session = 0, KilnOwner owner = 9, void* user = nullptr) {
    KilnMapRequest q{};
    q.size = sizeof q;
    q.op = op;
    q.generation = generation;
    q.session = session;
    q.screen = screen;
    q.tab = tab;
    q.zoom_step = -1;
    return map_table()->request(owner, &q, &on_done, user, id);
}

KilnResult center(uint64_t* id, double x, double z, int32_t zoom_step = -1, uint64_t generation = 0, uint64_t session = 0) {
    KilnMapRequest q{};
    q.size = sizeof q;
    q.op = KILN_MAP_OP_CENTER;
    q.generation = generation;
    q.session = session;
    q.x = x;
    q.z = z;
    q.zoom_step = zoom_step;
    return map_table()->request(9, &q, &on_done, nullptr, id);
}

// the first use (planned, nothing hooked) and kiln.ui's next post-frame UI tick (the hooks go in)
void ready() {
    state_now();
    fake::tick();
}

void reset() {
    measured();
    map_reset_for_tests();
    fake::raws.clear();
    fake::mids.clear();
    fake::client = ClientNow{7, 3, 100};
    fake::screen = KilnUiScreen{};
    fake::screen.size = sizeof fake::screen;
    fake::screen.ui_state = KILN_UI_STATE_PLAY;
    fake::screen.hud_screen = kInGame;
    fake::screen.ui_thread = ui_thread;
    this_thread = ui_thread;
    held.clear();
    toggles.clear();
    toggle_faults = false;
    ended.clear();
    focuses.clear();
    focus_faults = false;
    zoom_index = 1;
    g_ui = Ui{};
    fake::ticks = 50000;
    fake::hooks_outside_tick = 0;
    fake::tick_available = true;
    fake::refused_mid = 0;
}

// ---- the tests ----

void abi_and_availability() {
    reset();
    const KilnMapApi* t = map_table();
    CHECK(t->header.version >= 2 && t->header.size >= offsetof(KilnMapApi, request) + sizeof(void*) && t->state &&
              t->request,
          "the table is v2 (or later) with state and request");
    CHECK(t->state(nullptr) == KILN_ERR_INVALID_ARGUMENT, "state(null) is an invalid argument");
    KilnResult rc;
    KilnMapState s = state_now(&rc);
    fake::tick();
    s = state_now(&rc);
    const uint32_t want = (1u << KILN_MAP_OP_CLOSE) | (1u << KILN_MAP_OP_OPEN) | (1u << KILN_MAP_OP_SWITCH_TAB) |
                          (1u << KILN_MAP_OP_CENTER) | (1u << KILN_MAP_OP_OPEN_MENU);
    CHECK(rc == KILN_OK && s.ops == want && s.flags == (KILN_MAP_STATE_ZOOM | KILN_MAP_STATE_HOVER) && s.generation == 0 && s.zoom_step == -1 &&
              s.zoom_steps == 0,
          "measured: close, open, switch-tab and centre available, the zoom steps and the hover read, nothing shown yet");
    CHECK(s.reason[0] == 0, "nothing missing: the reason is empty (%s)", s.reason);
    CHECK(mid_at(0x4000) && mid_at(0x5000) && mid_at(0x6000), "the close decision, tab read and insertion mids are in");

    uint64_t id = 5;

    reset();
    unqualified.insert("map.close");
    ready();
    s = state_now(&rc);
    CHECK(rc == KILN_OK && !(s.ops & (1u << KILN_MAP_OP_CLOSE)) && (s.ops & (1u << KILN_MAP_OP_OPEN)) &&
              std::string(s.reason).find("map.close") != std::string::npos,
          "an unqualified build: close off with its reason, the others on (%s)", s.reason);
    CHECK(!mid_at(0x4000) && mid_at(0x5000), "and its mid is not put in");
    CHECK(ask(KILN_MAP_OP_CLOSE, &id) == KILN_ERR_UNAVAILABLE, "CLOSE refuses there");

    reset();
    huds.erase("InGameMenu");
    ready();
    s = state_now(&rc);
    CHECK(!(s.ops & (1u << KILN_MAP_OP_OPEN)) && !(s.ops & (1u << KILN_MAP_OP_OPEN_MENU)) &&
              ask(KILN_MAP_OP_OPEN_MENU, &id, 0, KILN_MAP_SCREEN_MENU_TAB, KILN_MAP_TAB_INVENTORY) == KILN_ERR_UNAVAILABLE &&
              std::string(s.reason).find("InGameMenu") != std::string::npos,
          "a HUD screen name kiln.types lacks: open and open-menu off with its reason");
    huds["InGameMenu"] = kMenu;

    reset();
    fake::constants.erase("map/tab.journal");
    ready();
    s = state_now(&rc);
    CHECK(!(s.ops & (1u << KILN_MAP_OP_SWITCH_TAB)) && (s.ops & (1u << KILN_MAP_OP_CLOSE)) &&
              !(s.ops & (1u << KILN_MAP_OP_OPEN_MENU)) &&
              ask(KILN_MAP_OP_OPEN_MENU, &id, 0, KILN_MAP_SCREEN_MENU_TAB, KILN_MAP_TAB_INVENTORY) == KILN_ERR_UNAVAILABLE,
          "a missing tab capture: switch-tab off, close stays");

    reset();
    fake::client_side = false;
    s = state_now(&rc);
    CHECK(rc == KILN_ERR_UNAVAILABLE && ask(KILN_MAP_OP_CLOSE, &id) == KILN_ERR_UNAVAILABLE,
          "a dedicated server: state and request unavailable");
    fake::client_side = true;
}

void arguments_and_threads() {
    reset();
    ready();
    uint64_t id = 5;
    CHECK(ask(KILN_MAP_OP_CLOSE, &id, 0, 0, 0, 0, 0) == KILN_ERR_INVALID_ARGUMENT && id == 0, "owner 0: invalid");
    CHECK(ask(9, &id) == KILN_ERR_INVALID_ARGUMENT, "an unknown op: invalid");
    CHECK(ask(KILN_MAP_OP_OPEN, &id, 0, 7) == KILN_ERR_INVALID_ARGUMENT, "OPEN with an unknown screen: invalid");
    CHECK(ask(KILN_MAP_OP_OPEN_MENU, &id, 0, KILN_MAP_SCREEN_STANDALONE, KILN_MAP_TAB_MAP) == KILN_ERR_INVALID_ARGUMENT &&
              ask(KILN_MAP_OP_OPEN_MENU, &id, 0, KILN_MAP_SCREEN_MENU_TAB, KILN_MAP_TAB_NONE) == KILN_ERR_INVALID_ARGUMENT &&
              ask(KILN_MAP_OP_OPEN_MENU, &id, 0, KILN_MAP_SCREEN_MENU_TAB, KILN_MAP_TAB_OTHER) == KILN_ERR_INVALID_ARGUMENT &&
              ask(KILN_MAP_OP_OPEN_MENU, &id, 0, KILN_MAP_SCREEN_MENU_TAB, KILN_MAP_TAB_SOCIAL) == KILN_ERR_UNAVAILABLE &&
              ask(KILN_MAP_OP_REVEAL, &id) == KILN_ERR_INVALID_ARGUMENT && id == 0, "OPEN_MENU validates screen and tab, reveal stays separate");
    CHECK(ask(KILN_MAP_OP_SWITCH_TAB, &id, 0, 0, 0) == KILN_ERR_INVALID_ARGUMENT, "SWITCH_TAB to no tab: invalid");
    CHECK(ask(KILN_MAP_OP_SWITCH_TAB, &id, 0, 0, KILN_MAP_TAB_SOCIAL) == KILN_ERR_UNAVAILABLE,
          "SWITCH_TAB to Social: unavailable (its gate is not mapped)");
    this_thread = 5;
    CHECK(ask(KILN_MAP_OP_CLOSE, &id) == KILN_ERR_WRONG_THREAD && id == 0, "another thread than the UI's: wrong thread");
    this_thread = ui_thread;
    fake::screen.ui_thread = 0;
    CHECK(ask(KILN_MAP_OP_CLOSE, &id) == KILN_ERR_WRONG_THREAD, "no UI frame seen yet: wrong thread");
    fake::screen.ui_thread = ui_thread;
    uint64_t ids[KILN_MAP_REQUESTS] = {};
    bool all = true;
    for (uint32_t i = 0; i < KILN_MAP_REQUESTS; ++i) all = all && ask(KILN_MAP_OP_CLOSE, &ids[i]) == KILN_OK && ids[i];
    CHECK(all && ask(KILN_MAP_OP_CLOSE, &id) == KILN_ERR_BUFFER_TOO_SMALL && id == 0,
          "%u open requests: the next is refused", KILN_MAP_REQUESTS);
    CHECK(state_now().pending == KILN_MAP_REQUESTS, "state counts them");
    map_owner_retired(9);
    FakeGame g;
    frame(g);
    CHECK(ended.empty() && state_now().pending == 0, "a retired owner's requests go without a call");
}

void state_and_generations() {
    reset();
    ready();
    FakeGame g;
    g_ui.hud = kInGame;
    frame(g);
    KilnMapState s = state_now();
    CHECK((s.flags & ~(KILN_MAP_STATE_ZOOM | KILN_MAP_STATE_HOVER)) == KILN_MAP_STATE_IN_GAME && s.screen == KILN_MAP_SCREEN_NONE && s.tab == KILN_MAP_TAB_NONE &&
              s.session == 3 && s.frame == g_frame,
          "in game, nothing open: flags IN_GAME only");
    g_ui = Ui{kMap, true, kTabMap};
    frame(g);
    s = state_now();
    const uint64_t g1 = s.generation;
    CHECK((s.flags & KILN_MAP_STATE_OPEN) && (s.flags & KILN_MAP_STATE_MENU) && s.screen == KILN_MAP_SCREEN_STANDALONE &&
              s.tab == KILN_MAP_TAB_MAP && g1 != 0,
          "the map key's map: open, standalone, tab Map, a generation");
    frame(g);
    CHECK(state_now().generation == g1, "the same map next frame: the same generation");
    g_ui.tab = kTabJournal;
    frame(g);
    s = state_now();
    CHECK(!(s.flags & KILN_MAP_STATE_OPEN) && s.tab == KILN_MAP_TAB_JOURNAL && s.generation == g1,
          "switched to the Journal tab: not open, tab Journal, the same menu");
    g_ui.tab = kTabMap;
    frame(g);
    s = state_now();
    CHECK((s.flags & KILN_MAP_STATE_OPEN) && s.generation != g1, "back on the map: a new generation (another showing)");
    g_ui.hud = kMenu;
    frame(g);
    const uint64_t g2 = state_now().generation;
    CHECK(state_now().screen == KILN_MAP_SCREEN_MENU_TAB && g2 != s.generation,
          "the HUD screen became the in-game menu: the menu tab, a new generation");
    g_ui.tab = 0;  // the Social tab: the tab number no captured key uses within 0..tab_last
    frame(g);
    CHECK(state_now().tab == KILN_MAP_TAB_SOCIAL, "tab 0 (no tab key captures it, within 0..6) reads as Social");
    fake::client.session = 4;
    frame(g);
    CHECK(state_now().generation != g2 && state_now().session == 4, "another client session: a new generation");
}

void close_normal() {
    reset();
    ready();
    FakeGame g;
    g_ui = Ui{kMap, true, kTabMap};
    frame(g);
    const uint64_t gen = state_now().generation;
    uint64_t id = 0;
    CHECK(ask(KILN_MAP_OP_CLOSE, &id, gen, 0, 0, 3, 9, &g) == KILN_OK && id != 0, "CLOSE of this screen: asked");
    CHECK(ended.empty(), "nothing ends before a UI frame");
    frame(g);
    CHECK((g_ui.rbx_after & 0xff) == 1 && (g_ui.rbx_after & ~0xffull) == 0x1234500,
          "the menu's close decision is set (bl = 1), the rest of rbx kept");
    CHECK(ended.size() == 1 && ended[0].r.id == id && ended[0].r.status == KILN_MAP_DONE &&
              ended[0].r.op == KILN_MAP_OP_CLOSE && ended[0].user == &g && ended[0].r.frame == g_frame,
          "done once after the frame: DONE (%s)", ended.empty() ? "" : ended[0].r.reason);
    KilnMapState s = state_now();
    CHECK((s.flags & KILN_MAP_STATE_CLOSING) && (s.flags & KILN_MAP_STATE_KILN_CLOSING) && s.pending == 0,
          "the state says closing, Kiln's close (presses are kept from the game)");
    // the game's fade: the menu still draws and reaches its decision; Kiln answers nothing more
    frame(g);
    CHECK((g_ui.rbx_after & 0xff) == 0, "next frame: the decision is the game's again (bl 0)");
    CHECK(state_now().flags & KILN_MAP_STATE_KILN_CLOSING, "still Kiln's close while the menu fades");
    // the fade is done: the menu stops drawing; the toggle lands a frame later
    g_ui.menu = false;
    frame(g);
    CHECK(state_now().flags & KILN_MAP_STATE_KILN_CLOSING, "the menu gone but the HUD not yet InGame: still closing");
    g_ui.hud = kInGame;
    frame(g);
    s = state_now();
    CHECK((s.flags & ~(KILN_MAP_STATE_ZOOM | KILN_MAP_STATE_HOVER)) == KILN_MAP_STATE_IN_GAME, "back in game: closing ends");
}

// Kiln's close keeps presses from the game only until the game left the menu's HUD screen: also when it returns to
// another screen than InGame (the screen the menu was opened over), and where kiln.types does not name InGame.
void close_returns_to_another_screen() {
    FakeGame g;
    uint64_t id = 0;
    reset();
    ready();
    g_ui = Ui{kMap, true, kTabMap};
    frame(g);
    ask(KILN_MAP_OP_CLOSE, &id);
    frame(g);
    CHECK(state_now().flags & KILN_MAP_STATE_KILN_CLOSING, "(set up: Kiln's close runs)");
    g_ui.menu = false;  // the fade is done; the toggle lands a frame later
    frame(g);
    CHECK(state_now().flags & KILN_MAP_STATE_KILN_CLOSING, "the menu gone, its HUD screen still up: presses still kept");
    g_ui.hud = kChest;  // the game returns to the screen the map was opened over
    frame(g);
    CHECK(!(state_now().flags & KILN_MAP_STATE_KILN_CLOSING),
          "the game returned to another screen than InGame: presses go to it again at once");

    reset();
    huds.erase("InGame");
    ready();
    g_ui = Ui{kMap, true, kTabMap};
    frame(g);
    ask(KILN_MAP_OP_CLOSE, &id);
    frame(g);
    g_ui.menu = false;
    frame(g);
    g_ui.hud = kInGame;
    frame(g);
    CHECK(!(state_now().flags & KILN_MAP_STATE_KILN_CLOSING),
          "kiln.types without InGame: the close still ends when the game leaves the menu's HUD screen");
    huds["InGame"] = kInGame;

    // no UI frame comes any more (the frame link off after a fault, the game stalled): presses are not kept for ever
    reset();
    ready();
    g_ui = Ui{kMap, true, kTabMap};
    frame(g);
    ask(KILN_MAP_OP_CLOSE, &id);
    frame(g);
    CHECK(state_now().flags & KILN_MAP_STATE_KILN_CLOSING, "(set up: Kiln's close runs)");
    fake::ticks += 1000;
    CHECK(state_now().flags & KILN_MAP_STATE_KILN_CLOSING, "a UI frame 1 s ago: still Kiln's close");
    fake::ticks += 1001;
    CHECK(!(state_now().flags & KILN_MAP_STATE_KILN_CLOSING) && (state_now().flags & KILN_MAP_STATE_CLOSING),
          "no UI frame for over 2 s: presses are no longer kept (the rest of the state stays as it was)");
}

void close_waits_for_the_mouse() {
    reset();
    ready();
    FakeGame g;
    g_ui = Ui{kMenu, true, kTabMap};
    frame(g);
    uint64_t id = 0;
    held = {0x01};
    CHECK(ask(KILN_MAP_OP_CLOSE, &id) == KILN_OK, "CLOSE while the left button is held");
    frame(g);
    frame(g);
    CHECK((g_ui.rbx_after & 0xff) == 0 && ended.empty() && state_now().pending == 1,
          "held: the decision is not set, the request waits");
    for (uint32_t i = 0; i < 2 * KILN_MAP_FRAMES; ++i) frame(g);  // held for many frames, less than the wait's time
    CHECK(ended.empty(), "a press held over %u frames (within the time): still waiting, not NOT_SEEN", 2 * KILN_MAP_FRAMES);
    held.clear();
    frame(g);
    CHECK((g_ui.rbx_after & 0xff) == 1 && ended.size() == 1 && ended[0].r.status == KILN_MAP_DONE,
          "released: closed in the next frame");

    reset();
    ready();
    g_ui = Ui{kMenu, true, kTabMap};
    frame(g);
    held = {0x05};
    ask(KILN_MAP_OP_CLOSE, &id);
    frame(g);
    fake::ticks += KILN_MAP_INPUT_WAIT_MS + 1;
    frame(g);
    CHECK((g_ui.rbx_after & 0xff) == 0 && ended.size() == 1 && ended[0].r.status == KILN_MAP_REFUSED &&
              ended[0].r.why == KILN_MAP_WHY_INPUT_HELD,
          "a side button held past the wait: refused INPUT_HELD, nothing closed");
    CHECK(!(state_now().flags & KILN_MAP_STATE_CLOSING), "and the map is not closing");
}

void close_refusals() {
    FakeGame g;
    uint64_t id = 0;
    // stale screen: the map closed and opened again before Kiln acts
    reset();
    ready();
    g_ui = Ui{kMap, true, kTabMap};
    frame(g);
    const uint64_t old = state_now().generation;
    g_ui.tab = kTabJournal;
    frame(g);
    g_ui.tab = kTabMap;
    frame(g);
    CHECK(state_now().generation != old, "(set up: another showing)");
    ask(KILN_MAP_OP_CLOSE, &id, old);
    frame(g);
    CHECK((g_ui.rbx_after & 0xff) == 0 && ended.size() == 1 && ended[0].r.why == KILN_MAP_WHY_STALE_SCREEN,
          "a handle of an earlier showing: refused STALE_SCREEN, nothing closed");
    // stale session
    reset();
    ready();
    g_ui = Ui{kMap, true, kTabMap};
    frame(g);
    ask(KILN_MAP_OP_CLOSE, &id, 0, 0, 0, 2);
    frame(g);
    CHECK((g_ui.rbx_after & 0xff) == 0 && ended.size() == 1 && ended[0].r.why == KILN_MAP_WHY_STALE_SESSION,
          "another session: refused STALE_SESSION");
    // not open
    reset();
    ready();
    g_ui = Ui{kInGame};
    frame(g);
    ask(KILN_MAP_OP_CLOSE, &id);
    frame(g);
    CHECK(ended.size() == 1 && ended[0].r.why == KILN_MAP_WHY_NOT_OPEN, "the map not shown: refused NOT_OPEN");
    // the menu on another tab: the map does not show
    reset();
    ready();
    g_ui = Ui{kMenu, true, kTabInventory};
    frame(g);
    ask(KILN_MAP_OP_CLOSE, &id);
    frame(g);
    CHECK((g_ui.rbx_after & 0xff) == 0 && ended.size() == 1 && ended[0].r.why == KILN_MAP_WHY_NOT_OPEN,
          "the menu on the Inventory tab: refused NOT_OPEN, the menu stays");
    // the game closes it in the same frame (the player's Escape): done, Kiln sets nothing
    reset();
    ready();
    g_ui = Ui{kMap, true, kTabMap};
    frame(g);
    ask(KILN_MAP_OP_CLOSE, &id);
    g_ui.bl = true;
    frame(g);
    CHECK((g_ui.rbx_after & 0xff) == 1 && ended.size() == 1 && ended[0].r.status == KILN_MAP_DONE &&
              (state_now().flags & KILN_MAP_STATE_CLOSING) && !(state_now().flags & KILN_MAP_STATE_KILN_CLOSING),
          "the game's own close in that frame: DONE, closing but not Kiln's");
    // the decision never reached: NOT_SEEN after KILN_MAP_FRAMES
    reset();
    ready();
    g_ui = Ui{kMap, true, kTabMap};
    frame(g);
    g_ui.decision = false;
    ask(KILN_MAP_OP_CLOSE, &id);
    for (uint32_t i = 0; i <= KILN_MAP_FRAMES; ++i) frame(g);
    CHECK(ended.size() == 1 && ended[0].r.why == KILN_MAP_WHY_NOT_SEEN, "the decision never reached: NOT_SEEN");
}

void switch_tabs() {
    FakeGame g;
    uint64_t id = 0;
    reset();
    ready();
    g_ui = Ui{kMenu, true, kTabInventory};
    frame(g);
    ask(KILN_MAP_OP_SWITCH_TAB, &id, state_now().generation, 0, KILN_MAP_TAB_MAP);
    frame(g);
    CHECK(g_ui.tab == kTabMap && ended.size() == 1 && ended[0].r.status == KILN_MAP_DONE,
          "SWITCH_TAB to Map: the tab byte is the map's before the game reads it, DONE");
    KilnMapState s = state_now();
    CHECK((s.flags & KILN_MAP_STATE_OPEN) && s.tab == KILN_MAP_TAB_MAP && s.screen == KILN_MAP_SCREEN_MENU_TAB,
          "and the map drew in that frame");
    ended.clear();
    ask(KILN_MAP_OP_SWITCH_TAB, &id, 0, 0, KILN_MAP_TAB_SKILLS);
    frame(g);
    CHECK(g_ui.tab == kTabSkills && ended.size() == 1 && ended[0].r.status == KILN_MAP_DONE, "to Skills");
    ended.clear();
    ask(KILN_MAP_OP_SWITCH_TAB, &id, 0, 0, KILN_MAP_TAB_SKILLS);
    frame(g);
    CHECK(ended.size() == 1 && ended[0].r.status == KILN_MAP_DONE, "to the tab already shown: DONE");
    // refusals: no menu, a closing menu, a stale menu
    reset();
    ready();
    g_ui = Ui{kInGame};
    frame(g);
    ask(KILN_MAP_OP_SWITCH_TAB, &id, 0, 0, KILN_MAP_TAB_MAP);
    frame(g);
    CHECK(ended.size() == 1 && ended[0].r.why == KILN_MAP_WHY_NOT_OPEN, "no menu: NOT_OPEN");
    reset();
    ready();
    g_ui = Ui{kMenu, true, kTabMap, true};  // the player's Escape this frame
    frame(g);
    g_ui.bl = false;
    ask(KILN_MAP_OP_SWITCH_TAB, &id, 0, 0, KILN_MAP_TAB_JOURNAL);
    frame(g);
    CHECK(g_ui.tab == kTabMap && ended.size() == 1 && ended[0].r.why == KILN_MAP_WHY_CLOSING,
          "a closing menu: CLOSING, the tab untouched");
    reset();
    ready();
    g_ui = Ui{kMenu, true, kTabInventory};
    frame(g);
    const uint64_t old = state_now().generation;
    g_ui.hud = kInGame;
    g_ui.menu = false;
    frame(g);
    g_ui.hud = kMenu;
    g_ui.menu = true;
    frame(g);
    ask(KILN_MAP_OP_SWITCH_TAB, &id, old, 0, KILN_MAP_TAB_MAP);
    frame(g);
    CHECK(g_ui.tab == kTabInventory && ended.size() == 1 && ended[0].r.why == KILN_MAP_WHY_STALE_SCREEN,
          "the menu closed and opened again: STALE_SCREEN, the tab untouched");
}

void open_map() {
    FakeGame g;
    uint64_t id = 0;
    reset();
    ready();
    g_ui = Ui{kInGame};
    frame(g);
    CHECK(ask(KILN_MAP_OP_OPEN, &id, 0, KILN_MAP_SCREEN_STANDALONE) == KILN_OK, "OPEN standalone from the game's HUD");
    frame(g);
    CHECK(toggles.size() == 1 && toggles[0].fn == 0x7000 && toggles[0].ctx == ui_app_ctx && toggles[0].type == kMap,
          "toggleHudScreen(UiApp, Map) at the insertion point");
    CHECK(ended.empty(), "not done before the map shows");
    frame(g);  // the queued command lands
    CHECK(toggles.size() == 1, "asked once");
    g_ui = Ui{kMap, true, kTabMap};
    frame(g);
    CHECK(ended.size() == 1 && ended[0].r.status == KILN_MAP_DONE && ended[0].r.op == KILN_MAP_OP_OPEN,
          "the map shows: DONE");

    reset();
    ready();
    g_ui = Ui{kInGame};
    frame(g);
    ask(KILN_MAP_OP_OPEN, &id, 0, KILN_MAP_SCREEN_MENU_TAB);
    frame(g);
    CHECK(toggles.size() == 1 && toggles[0].type == kMenu, "OPEN as the menu tab: toggleHudScreen(UiApp, InGameMenu)");
    g_ui = Ui{kMenu, true, kTabCrafting};  // the menu opens on its last tab
    frame(g);
    CHECK(g_ui.tab == kTabMap && ended.size() == 1 && ended[0].r.status == KILN_MAP_DONE,
          "its first frame switches to the map tab: DONE");

    reset();
    ready();
    g_ui = Ui{kMenu, true, kTabJournal};
    frame(g);
    ask(KILN_MAP_OP_OPEN, &id, 0, KILN_MAP_SCREEN_STANDALONE);
    frame(g);
    frame(g);
    CHECK(toggles.empty() && g_ui.tab == kTabMap && ended.size() == 1 && ended[0].r.status == KILN_MAP_DONE,
          "the menu up on another tab: OPEN switches it to the map, no toggle");

    reset();
    ready();
    g_ui = Ui{kMap, true, kTabMap};
    frame(g);
    ask(KILN_MAP_OP_OPEN, &id, 0, KILN_MAP_SCREEN_STANDALONE);
    frame(g);
    CHECK(toggles.empty() && ended.size() == 1 && ended[0].r.status == KILN_MAP_DONE, "already open: DONE, nothing asked");

    reset();
    ready();
    g_ui = Ui{kChest};
    frame(g);
    ask(KILN_MAP_OP_OPEN, &id, 0, KILN_MAP_SCREEN_STANDALONE);
    frame(g);
    CHECK(toggles.empty() && ended.size() == 1 && ended[0].r.why == KILN_MAP_WHY_BUSY, "a chest open: BUSY");

    reset();
    ready();
    g_ui = Ui{kInGame};
    frame(g);
    fake::screen.ui_state = 2;  // the main menu
    ask(KILN_MAP_OP_OPEN, &id, 0, KILN_MAP_SCREEN_STANDALONE);
    frame(g);
    CHECK(toggles.empty() && ended.size() == 1 && ended[0].r.why == KILN_MAP_WHY_NOT_IN_GAME, "no world's HUD: NOT_IN_GAME");

    reset();
    ready();
    g_ui = Ui{kInGame};
    frame(g);
    ask(KILN_MAP_OP_OPEN, &id, 0, KILN_MAP_SCREEN_STANDALONE);
    for (uint32_t i = 0; i <= KILN_MAP_FRAMES + 1; ++i) frame(g);
    CHECK(toggles.size() == 1 && ended.size() == 1 && ended[0].r.why == KILN_MAP_WHY_NOT_SEEN,
          "the game never showed it: NOT_SEEN");

    reset();
    ready();
    g_ui = Ui{kInGame};
    frame(g);
    toggle_faults = true;
    ask(KILN_MAP_OP_OPEN, &id, 0, KILN_MAP_SCREEN_STANDALONE);
    frame(g);
    CHECK(ended.size() == 1 && ended[0].r.why == KILN_MAP_WHY_UNAVAILABLE &&
              !(state_now().ops & (1u << KILN_MAP_OP_OPEN)),
          "a fault in toggleHudScreen: UNAVAILABLE, open off for the session");
}

// ---- kiln#282: a mod's HUD minimap draws the game's map canvas; only the map screen counts as open ----

bool closed_view() {
    KilnMapView v{};
    v.size = sizeof v;
    return map_table()->view(&v) == KILN_OK && !(v.flags & KILN_MAP_VIEW_OPEN);
}

void open_on_tab() {
    FakeGame g;
    zoom_view(g);
    uint64_t id = 0;
    reset();
    ready();
    g_ui = Ui{kInGame};
    g_ui.minimap = true;
    frame(g);
    CHECK(ask(KILN_MAP_OP_OPEN_MENU, &id, 0, KILN_MAP_SCREEN_MENU_TAB, KILN_MAP_TAB_INVENTORY) == KILN_OK && id,
          "OPEN_MENU from a minimap HUD");
    frame(g);
    frame(g);
    CHECK(ended.empty() && toggles.size() == 1 && toggles[0].type == kMenu, "one menu toggle, no early completion");
    g_ui = Ui{kMenu, true, kTabMap};  // the game's remembered tab
    g_ui.minimap = g_ui.minimap_late = true;
    frame(g);
    KilnMapState s = state_now();
    CHECK(g_ui.tab == kTabInventory && s.tab == KILN_MAP_TAB_INVENTORY && (s.flags & KILN_MAP_STATE_MENU) &&
              !(s.flags & KILN_MAP_STATE_OPEN) && closed_view() && ended.size() == 1 &&
              ended[0].r.id == id && ended[0].r.op == KILN_MAP_OP_OPEN_MENU && ended[0].r.status == KILN_MAP_DONE,
          "Inventory on the first draw, no map frame and no second request");
    ended.clear();
    ask(KILN_MAP_OP_OPEN_MENU, &id, 0, KILN_MAP_SCREEN_MENU_TAB, KILN_MAP_TAB_MAP);
    frame(g);
    CHECK(g_ui.tab == kTabMap && (state_now().flags & KILN_MAP_STATE_OPEN) && ended.size() == 1 &&
              ended[0].r.status == KILN_MAP_DONE && toggles.size() == 1, "already in the menu, show Map once");
    ended.clear();
    ask(KILN_MAP_OP_OPEN_MENU, &id, 0, KILN_MAP_SCREEN_MENU_TAB, KILN_MAP_TAB_SKILLS);
    frame(g);
    CHECK(g_ui.tab == kTabSkills && ended.size() == 1 && ended[0].r.status == KILN_MAP_DONE && toggles.size() == 1,
          "Map already showing does not satisfy a Skills request");
    ended.clear();
    ask(KILN_MAP_OP_OPEN, &id, 0, KILN_MAP_SCREEN_MENU_TAB, KILN_MAP_TAB_INVENTORY);
    frame(g);
    frame(g);
    CHECK(g_ui.tab == kTabMap && ended.size() == 1 && ended[0].r.status == KILN_MAP_DONE, "legacy OPEN ignores tab");

    reset();
    ready();
    g_ui = Ui{kChest};
    frame(g);
    ask(KILN_MAP_OP_OPEN_MENU, &id, 0, KILN_MAP_SCREEN_MENU_TAB, KILN_MAP_TAB_JOURNAL);
    frame(g);
    CHECK(toggles.empty() && ended.size() == 1 && ended[0].r.why == KILN_MAP_WHY_BUSY &&
              std::string(ended[0].r.reason).find("menu was not opened") != std::string::npos,
          "OPEN_MENU leaves a chest alone (%s)", ended.empty() ? "" : ended[0].r.reason);

    // OPEN_MENU when the game's remembered tab already matches the requested tab
    reset();
    ready();
    g_ui = Ui{kInGame};
    frame(g);
    ask(KILN_MAP_OP_OPEN_MENU, &id, 0, KILN_MAP_SCREEN_MENU_TAB, KILN_MAP_TAB_INVENTORY);
    frame(g);
    g_ui = Ui{kMenu, true, kTabInventory};
    frame(g);
    CHECK(g_ui.tab == kTabInventory && ended.size() == 1 && ended[0].r.status == KILN_MAP_DONE &&
              toggles.size() == 1 && !(state_now().flags & KILN_MAP_STATE_OPEN),
          "OPEN_MENU when the remembered tab already matches completes on first draw");

    // OPEN_MENU while the standalone M map is open: switches in place without toggling
    reset();
    ready();
    g_ui = Ui{kMap, true, kTabMap};
    frame(g);
    ask(KILN_MAP_OP_OPEN_MENU, &id, 0, KILN_MAP_SCREEN_MENU_TAB, KILN_MAP_TAB_MAP);
    frame(g);
    CHECK(toggles.empty() && g_ui.tab == kTabMap && (state_now().flags & KILN_MAP_STATE_OPEN) &&
              ended.size() == 1 && ended[0].r.status == KILN_MAP_DONE,
          "OPEN_MENU(Map) on standalone M map completes without toggling");
    ended.clear();
    ask(KILN_MAP_OP_OPEN_MENU, &id, 0, KILN_MAP_SCREEN_MENU_TAB, KILN_MAP_TAB_INVENTORY);
    frame(g);
    CHECK(toggles.empty() && g_ui.tab == kTabInventory && !(state_now().flags & KILN_MAP_STATE_OPEN) &&
              ended.size() == 1 && ended[0].r.status == KILN_MAP_DONE,
          "OPEN_MENU(Inventory) on standalone M map switches to Inventory without toggling");

    // Main menu, stale session and timeout
    reset();
    ready();
    g_ui = Ui{kInGame};
    frame(g);
    fake::screen.ui_state = 2;
    ask(KILN_MAP_OP_OPEN_MENU, &id, 0, KILN_MAP_SCREEN_MENU_TAB, KILN_MAP_TAB_INVENTORY);
    frame(g);
    CHECK(toggles.empty() && ended.size() == 1 && ended[0].r.why == KILN_MAP_WHY_NOT_IN_GAME,
          "OPEN_MENU from main menu: NOT_IN_GAME");

    reset();
    ready();
    g_ui = Ui{kInGame};
    frame(g);
    ask(KILN_MAP_OP_OPEN_MENU, &id, 0, KILN_MAP_SCREEN_MENU_TAB, KILN_MAP_TAB_INVENTORY, 2);
    frame(g);
    CHECK(toggles.empty() && ended.size() == 1 && ended[0].r.why == KILN_MAP_WHY_STALE_SESSION,
          "OPEN_MENU with stale session: STALE_SESSION");

    reset();
    ready();
    g_ui = Ui{kInGame};
    frame(g);
    ask(KILN_MAP_OP_OPEN_MENU, &id, 0, KILN_MAP_SCREEN_MENU_TAB, KILN_MAP_TAB_INVENTORY);
    for (uint32_t i = 0; i <= KILN_MAP_FRAMES + 1; ++i) frame(g);
    CHECK(toggles.size() == 1 && ended.size() == 1 && ended[0].r.why == KILN_MAP_WHY_NOT_SEEN,
          "OPEN_MENU when menu never opens: NOT_SEEN");

    reset();
    ready();
    g_ui = Ui{kInGame};
    frame(g);
    ask(KILN_MAP_OP_OPEN_MENU, &id, 0, KILN_MAP_SCREEN_MENU_TAB, KILN_MAP_TAB_CHARACTER);
    uint64_t next = 0;
    ask(KILN_MAP_OP_OPEN_MENU, &next, 0, KILN_MAP_SCREEN_MENU_TAB, KILN_MAP_TAB_JOURNAL);
    frame(g);
    frame(g);
    CHECK(toggles.size() == 1 && ended.empty(), "two pending tab requests never toggle the menu twice");
    g_ui = Ui{kMenu, true, kTabMap};
    frame(g);
    CHECK(g_ui.tab == kTabCharacter && ended.size() == 1 && ended[0].r.id == id, "first requested tab draws first");
    frame(g);
    CHECK(g_ui.tab == kTabJournal && ended.size() == 2 && ended[1].r.id == next, "second requested tab draws second");
    g_ui.bl = true;
    frame(g);
    ask(KILN_MAP_OP_OPEN_MENU, &id, 0, KILN_MAP_SCREEN_MENU_TAB, KILN_MAP_TAB_CRAFTING);
    frame(g);
    CHECK(g_ui.tab == kTabJournal && ended.size() == 3 && ended.back().r.why == KILN_MAP_WHY_CLOSING,
          "a closing menu keeps its tab");

    // Regression: OPEN_MENU queued behind SWITCH_TAB on a menu that starts closing in the same frame must refuse
    // CLOSING right away rather than deferring switch_tab and hanging for KILN_MAP_FRAMES when the menu closes.
    reset();
    ready();
    g_ui = Ui{kMenu, true, kTabMap};
    frame(g);
    ask(KILN_MAP_OP_SWITCH_TAB, &id, 0, 0, KILN_MAP_TAB_JOURNAL);
    ask(KILN_MAP_OP_OPEN_MENU, &next, 0, KILN_MAP_SCREEN_MENU_TAB, KILN_MAP_TAB_INVENTORY);
    g_ui.bl = true;
    frame(g);
    CHECK(g_ui.tab == kTabJournal && ended.size() == 2 && ended[0].r.id == id && ended[0].r.status == KILN_MAP_DONE &&
              ended[1].r.id == next && ended[1].r.why == KILN_MAP_WHY_CLOSING && state_now().pending == 0,
          "OPEN_MENU behind SWITCH_TAB on a closing menu refuses CLOSING immediately");

    // Regression: OPEN_MENU deferred at on_insertion_body behind SWITCH_TAB must recover (not hang 120 frames)
    // if the menu closes before the next frame's tab read.
    reset();
    ready();
    g_ui = Ui{kMenu, true, kTabMap};
    frame(g);
    ask(KILN_MAP_OP_SWITCH_TAB, &id, 0, 0, KILN_MAP_TAB_JOURNAL);
    ask(KILN_MAP_OP_OPEN_MENU, &next, 0, KILN_MAP_SCREEN_MENU_TAB, KILN_MAP_TAB_INVENTORY);
    frame(g);
    CHECK(g_ui.tab == kTabJournal && ended.size() == 1 && ended[0].r.id == id && state_now().pending == 1,
          "(set up: SWITCH_TAB ran, OPEN_MENU deferred to next tab read)");
    ended.clear();
    g_ui = Ui{kInGame};
    fake::screen.hud_screen = kInGame;
    frame(g);
    CHECK(toggles.size() == 1 && toggles[0].type == kMenu && ended.empty(),
          "menu closed before next tab read: stale switch_tab clears and OPEN_MENU toggles the menu open");
    g_ui = Ui{kMenu, true, kTabMap};
    frame(g);
    CHECK(g_ui.tab == kTabInventory && ended.size() == 1 && ended[0].r.id == next &&
              ended[0].r.status == KILN_MAP_DONE && state_now().pending == 0,
          "recovered OPEN_MENU lands on Inventory on first draw");

    // Same recovery when the menu vanishes while another screen (e.g. chest) is up: BUSY, not a 120-frame hang.
    reset();
    ready();
    g_ui = Ui{kMenu, true, kTabMap};
    frame(g);
    ask(KILN_MAP_OP_SWITCH_TAB, &id, 0, 0, KILN_MAP_TAB_JOURNAL);
    ask(KILN_MAP_OP_OPEN_MENU, &next, 0, KILN_MAP_SCREEN_MENU_TAB, KILN_MAP_TAB_INVENTORY);
    frame(g);
    ended.clear();
    g_ui = Ui{kChest};
    frame(g);
    CHECK(toggles.empty() && ended.size() == 1 && ended[0].r.id == next && ended[0].r.why == KILN_MAP_WHY_BUSY &&
              state_now().pending == 0,
          "menu replaced before deferred tab read: refuses BUSY immediately");

    reset();
    ready();
    ask(KILN_MAP_OP_OPEN_MENU, &id, 0, KILN_MAP_SCREEN_MENU_TAB, KILN_MAP_TAB_CHARACTER);
    tabs_off_after_fault();
    frame(g);
    CHECK(toggles.empty() && ended.size() == 1 && ended[0].r.why == KILN_MAP_WHY_UNAVAILABLE,
          "tab hook lost before insertion, no toggle");

    // Mid-flight fault: tab hook lost after toggleHudScreen already ran ends UNAVAILABLE right away, not NOT_SEEN.
    reset();
    ready();
    g_ui = Ui{kInGame};
    frame(g);
    ask(KILN_MAP_OP_OPEN_MENU, &id, 0, KILN_MAP_SCREEN_MENU_TAB, KILN_MAP_TAB_INVENTORY);
    frame(g);
    CHECK(toggles.size() == 1 && ended.empty(), "(set up: toggleHudScreen already asked)");
    tabs_off_after_fault();
    frame(g);
    CHECK(ended.size() == 1 && ended[0].r.id == id && ended[0].r.why == KILN_MAP_WHY_UNAVAILABLE &&
              !(state_now().ops & (1u << KILN_MAP_OP_OPEN_MENU)),
          "tab hook lost after toggle: OPEN_MENU ends UNAVAILABLE immediately");

    // toggleHudScreen fault during OPEN_MENU: reports menu fault, turns OPEN and OPEN_MENU off, ends queued sibling.
    reset();
    ready();
    g_ui = Ui{kInGame};
    frame(g);
    toggle_faults = true;
    ask(KILN_MAP_OP_OPEN_MENU, &id, 0, KILN_MAP_SCREEN_MENU_TAB, KILN_MAP_TAB_INVENTORY);
    ask(KILN_MAP_OP_OPEN_MENU, &next, 0, KILN_MAP_SCREEN_MENU_TAB, KILN_MAP_TAB_JOURNAL);
    frame(g);
    s = state_now();
    CHECK(ended.size() == 2 && ended[0].r.id == id && ended[0].r.why == KILN_MAP_WHY_UNAVAILABLE &&
              std::string(ended[0].r.reason).find("opening the menu faulted") != std::string::npos &&
              ended[1].r.id == next && ended[1].r.why == KILN_MAP_WHY_UNAVAILABLE &&
              !(s.ops & (1u << KILN_MAP_OP_OPEN)) && !(s.ops & (1u << KILN_MAP_OP_OPEN_MENU)) &&
              ask(KILN_MAP_OP_OPEN_MENU, &id, 0, KILN_MAP_SCREEN_MENU_TAB, KILN_MAP_TAB_INVENTORY) == KILN_ERR_UNAVAILABLE,
          "toggleHudScreen fault on OPEN_MENU disables OPEN and OPEN_MENU and ends queued waiters (%s)",
          ended.empty() ? "" : ended[0].r.reason);

    // Tab write fault during OPEN_MENU: turns SWITCH_TAB and OPEN_MENU off and ends UNAVAILABLE.
    reset();
    ready();
    g_ui = Ui{kMenu, true, kTabMap};
    frame(g);
    auto keep_write = env().write;
    env().write = [](uintptr_t, const void*, size_t) { return false; };
    ask(KILN_MAP_OP_OPEN_MENU, &id, 0, KILN_MAP_SCREEN_MENU_TAB, KILN_MAP_TAB_INVENTORY);
    frame(g);
    env().write = keep_write;
    s = state_now();
    CHECK(g_ui.tab == kTabMap && ended.size() == 1 && ended[0].r.why == KILN_MAP_WHY_UNAVAILABLE &&
              !(s.ops & (1u << KILN_MAP_OP_SWITCH_TAB)) && !(s.ops & (1u << KILN_MAP_OP_OPEN_MENU)),
          "tab write fault on OPEN_MENU disables SWITCH_TAB and OPEN_MENU");

    // toggleHudScreen fault when the owning mod retires during the unlocked call still turns OPEN and OPEN_MENU off.
    reset();
    ready();
    g_ui = Ui{kInGame};
    frame(g);
    auto keep_toggle = env().call_map_toggle;
    env().call_map_toggle = [](uintptr_t, uintptr_t, uint8_t) {
        map_owner_retired(9);
        return false;
    };
    ask(KILN_MAP_OP_OPEN_MENU, &id, 0, KILN_MAP_SCREEN_MENU_TAB, KILN_MAP_TAB_INVENTORY);
    frame(g);
    env().call_map_toggle = keep_toggle;
    s = state_now();
    CHECK(ended.empty() && !(s.ops & (1u << KILN_MAP_OP_OPEN)) && !(s.ops & (1u << KILN_MAP_OP_OPEN_MENU)),
          "toggleHudScreen fault after owner retirement still disables OPEN and OPEN_MENU");
}

void minimap_is_not_the_map() {
    FakeGame g;
    zoom_view(g);
    uint64_t id = 0;
    // the game's HUD with a minimap: nothing is open
    reset();
    ready();
    g_ui = Ui{kInGame};
    g_ui.minimap = true;
    frame(g);
    KilnMapState s = state_now();
    CHECK((s.flags & ~(KILN_MAP_STATE_ZOOM | KILN_MAP_STATE_HOVER)) == KILN_MAP_STATE_IN_GAME &&
              s.screen == KILN_MAP_SCREEN_NONE && s.tab == KILN_MAP_TAB_NONE && s.zoom_step == -1 && closed_view(),
          "the HUD with a minimap drawing the map canvas: not open, IN_GAME only, screen NONE, Map.View closed");

    // Map.Open(MenuTab) from that HUD (the report): the toggle is asked, the menu opens on its map tab, SwitchTab works
    CHECK(ask(KILN_MAP_OP_OPEN, &id, 0, KILN_MAP_SCREEN_MENU_TAB) == KILN_OK, "OPEN as the menu tab from the HUD");
    frame(g);
    CHECK(toggles.size() == 1 && toggles[0].type == kMenu && ended.empty(),
          "a minimap drawing: not \"shows already\": toggleHudScreen(UiApp, InGameMenu) is called, not done yet");
    CHECK(!(state_now().flags & KILN_MAP_STATE_OPEN), "and the state still says not open");
    g_ui = Ui{kMenu, true, kTabCrafting};  // the menu opens on its last tab; the minimap still draws
    g_ui.minimap = true;
    frame(g);
    s = state_now();
    CHECK(g_ui.tab == kTabMap && ended.size() == 1 && ended[0].r.status == KILN_MAP_DONE &&
              (s.flags & KILN_MAP_STATE_OPEN) && (s.flags & KILN_MAP_STATE_MENU) && s.screen == KILN_MAP_SCREEN_MENU_TAB &&
              s.tab == KILN_MAP_TAB_MAP && !(s.flags & KILN_MAP_STATE_IN_GAME),
          "its first frame shows the map tab: DONE, open, MENU_TAB, tab Map, not IN_GAME");
    KilnMapView v{};
    v.size = sizeof v;
    map_table()->view(&v);
    CHECK((v.flags & KILN_MAP_VIEW_OPEN) && v.map_x == -400 && v.map_width == 2560 && v.zoom == 0.25f,
          "Map.View has the map screen's numbers, not the minimap's that drew first in the frame");
    ended.clear();
    CHECK(ask(KILN_MAP_OP_SWITCH_TAB, &id, s.generation, 0, KILN_MAP_TAB_INVENTORY) == KILN_OK, "then SWITCH_TAB");
    frame(g);
    s = state_now();
    CHECK(g_ui.tab == kTabInventory && ended.size() == 1 && ended[0].r.status == KILN_MAP_DONE &&
              !(s.flags & KILN_MAP_STATE_OPEN) && s.tab == KILN_MAP_TAB_INVENTORY,
          "SWITCH_TAB to Inventory: DONE (not NOT_OPEN), the map no longer open, tab Inventory");
    // Inventory up, the minimap drawing: OPEN switches back to the map tab; CLOSE and CENTER see no map
    ended.clear();
    ask(KILN_MAP_OP_CLOSE, &id);
    frame(g);
    CHECK((g_ui.rbx_after & 0xff) == 0 && ended.size() == 1 && ended[0].r.why == KILN_MAP_WHY_NOT_OPEN,
          "CLOSE on the Inventory tab with a minimap drawing: NOT_OPEN, the menu's close decision untouched");
    ended.clear();
    center(&id, 10, 10);
    frame(g);
    CHECK(focuses.empty() && ended.size() == 1 && ended[0].r.why == KILN_MAP_WHY_NOT_OPEN,
          "CENTER there: NOT_OPEN, the game's focus never called on the minimap's view");
    ended.clear();
    ask(KILN_MAP_OP_OPEN, &id, 0, KILN_MAP_SCREEN_STANDALONE);
    frame(g);
    frame(g);
    CHECK(toggles.size() == 1 && g_ui.tab == kTabMap && ended.size() == 1 && ended[0].r.status == KILN_MAP_DONE,
          "OPEN with the menu on Inventory: switched to the map tab, DONE");
    // closing resets the state: the fade, the menu gone, back on the HUD with the minimap
    ended.clear();
    ask(KILN_MAP_OP_CLOSE, &id);
    frame(g);
    CHECK((g_ui.rbx_after & 0xff) == 1 && ended.size() == 1 && ended[0].r.status == KILN_MAP_DONE &&
              (state_now().flags & KILN_MAP_STATE_CLOSING),
          "CLOSE of the open map with a minimap drawing: the game's own close, DONE, closing");
    g_ui.menu = false;
    frame(g);
    g_ui.hud = kInGame;
    frame(g);
    s = state_now();
    CHECK((s.flags & ~(KILN_MAP_STATE_ZOOM | KILN_MAP_STATE_HOVER)) == KILN_MAP_STATE_IN_GAME &&
              s.screen == KILN_MAP_SCREEN_NONE && closed_view(),
          "back on the HUD with the minimap: not open, not closing, IN_GAME only, Map.View closed");

    // Map.Open(Standalone) from the HUD with a minimap: the M map opens
    reset();
    ready();
    g_ui = Ui{kInGame};
    g_ui.minimap = true;
    frame(g);
    ask(KILN_MAP_OP_OPEN, &id, 0, KILN_MAP_SCREEN_STANDALONE);
    frame(g);
    CHECK(toggles.size() == 1 && toggles[0].type == kMap && ended.empty(), "OPEN standalone: toggleHudScreen(UiApp, Map)");
    g_ui = Ui{kMap, true, kTabMap};
    g_ui.minimap = true;
    g_ui.minimap_late = true;
    frame(g);
    s = state_now();
    CHECK(ended.size() == 1 && ended[0].r.status == KILN_MAP_DONE && (s.flags & KILN_MAP_STATE_OPEN) &&
              s.screen == KILN_MAP_SCREEN_STANDALONE && s.zoom_steps == 4,
          "the M map shows: DONE, open, STANDALONE, its zoom steps read");
    v = KilnMapView{};
    v.size = sizeof v;
    map_table()->view(&v);
    CHECK((v.flags & KILN_MAP_VIEW_OPEN) && v.map_x == -400 && v.zoom == 0.25f,
          "the minimap before and after the menu in the same frame: Map.View is still the M map's");
    // CENTER on the M map with the minimap drawing late: the map's own view gets the focus, once
    ended.clear();
    center(&id, 4000, 3000, -1, s.generation);
    frame(g);
    CHECK(focuses.size() == 1 && focuses[0].view == reinterpret_cast<uintptr_t>(g.view) && ended.size() == 1 &&
              ended[0].r.status == KILN_MAP_DONE,
          "CENTER: the focus on the M map's view block, not the minimap's");
    // the minimap alone again (the map closed by the game): CENTER refused, nothing focused
    g_ui = Ui{kInGame};
    g_ui.minimap = true;
    frame(g);
    ended.clear();
    center(&id, 10, 10);
    frame(g);
    CHECK(focuses.size() == 1 && ended.size() == 1 && ended[0].r.why == KILN_MAP_WHY_NOT_OPEN && closed_view(),
          "the HUD with only the minimap: CENTER NOT_OPEN, no focus on the minimap's view");
}

// Without the menu's tab read (an unmeasured build: map.tabs off), the HUD screen this frame draws decides: the plain
// game HUD is not the map screen.
void minimap_without_the_tab_read() {
    FakeGame g;
    uint64_t id = 0;
    reset();
    unqualified.insert("map.tabs");
    ready();
    CHECK(!mid_at(0x5000) && (state_now().ops & (1u << KILN_MAP_OP_OPEN)), "(set up: no tab read, OPEN on)");
    g_ui = Ui{kInGame};
    g_ui.minimap = true;
    frame(g);
    CHECK(!(state_now().flags & KILN_MAP_STATE_OPEN) && closed_view(), "the HUD with a minimap: not open");
    ask(KILN_MAP_OP_OPEN, &id, 0, KILN_MAP_SCREEN_STANDALONE);
    frame(g);
    CHECK(toggles.size() == 1 && toggles[0].type == kMap && ended.empty(), "OPEN standalone: the toggle is asked");
    g_ui = Ui{kMap, true, kTabMap};  // the menu draws the map (no tab read mid to see it)
    g_ui.minimap = true;
    frame(g);
    KilnMapState s = state_now();
    CHECK(ended.size() == 1 && ended[0].r.status == KILN_MAP_DONE && (s.flags & KILN_MAP_STATE_OPEN) &&
              s.screen == KILN_MAP_SCREEN_STANDALONE,
          "the M map's first frame (its live HUD is Map): DONE, open, STANDALONE");
    // the live HUD chain not readable: kiln.ui's last completed frame says
    g_ui = Ui{kInGame};
    g_ui.minimap = true;
    frame(g);
    fake::unreadable.insert(reinterpret_cast<uintptr_t>(g.sys + 0x80));
    frame(g);
    CHECK(!(state_now().flags & KILN_MAP_STATE_OPEN), "no live HUD, the last frame's HUD InGame: the minimap is not open");
    fake::unreadable.clear();
}

// kiln.log says once which rule tells the map screen's draw on this build (kiln#282 review).
bool rule_logged(const char* part) {
    size_t n = 0;
    for (auto& l : fake::logs)
        n += l.find("the map shows when the game's map canvas draws") != std::string::npos && l.find(part) != std::string::npos;
    return n == 1;
}

void the_rule_is_logged_once() {
    FakeGame g;
    reset();
    fake::logs.clear();
    ready();
    frame(g);
    CHECK(rule_logged("between the menu's map-tab read and its close decision"), "every mid in: the tab read to the close");
    reset();
    fake::logs.clear();
    fake::refused_mid = 0x4000;
    ready();
    CHECK(rule_logged("to the end of the UI frame (no close decision here)"), "no close decision: the tab read to the frame's end");
    reset();
    fake::logs.clear();
    unqualified.insert("map.tabs");
    ready();
    CHECK(rule_logged("on any game screen but the HUD (no tab read here"), "no tab read: the HUD screen, said once");
}

// The gate switched a menu mid off after a fault in it (its on_disabled; the fake drops the mid as the gate does).
void drop_mid(uintptr_t target) {
    fake::mids.erase(std::remove_if(fake::mids.begin(), fake::mids.end(),
                                    [&](const fake::Mid& m) { return m.target == target; }),
                     fake::mids.end());
}

// A fault in the menu's tab read or close decision: that op goes off for the session, its waiting requests end
// UNAVAILABLE after the frame, and the map screen's draw is still told (kiln#282 review: the map never stays "closed").
void menu_mids_go_off_after_a_fault() {
    FakeGame g;
    zoom_view(g);
    uint64_t id = 0, waiting = 0;
    // the tab read: SWITCH_TAB off, the HUD screen tells the map screen's draw again
    reset();
    ready();
    g_ui = Ui{kMap, true, kTabMap};
    g_ui.minimap = true;
    frame(g);
    KilnMapState s = state_now();
    CHECK((s.flags & KILN_MAP_STATE_OPEN) && s.screen == KILN_MAP_SCREEN_STANDALONE, "(set up: the M map shows)");
    CHECK(ask(KILN_MAP_OP_SWITCH_TAB, &waiting, s.generation, 0, KILN_MAP_TAB_INVENTORY) == KILN_OK, "a SWITCH_TAB waits");
    tabs_off_after_fault();
    drop_mid(0x5000);
    ended.clear();
    g_ui.minimap = false;  // the HUD-screen rule cannot tell a minimap over the M map (docs/kiln/services/map.md)
    frame(g);
    s = state_now();
    CHECK(ended.size() == 1 && ended[0].r.id == waiting && ended[0].r.why == KILN_MAP_WHY_UNAVAILABLE && g_ui.tab == kTabMap,
          "the tab read faulted: the waiting SWITCH_TAB ends UNAVAILABLE after the frame, the tab untouched");
    CHECK(!(s.ops & (1u << KILN_MAP_OP_SWITCH_TAB)) &&
              ask(KILN_MAP_OP_SWITCH_TAB, &id, 0, 0, KILN_MAP_TAB_INVENTORY) == KILN_ERR_UNAVAILABLE &&
              ask(KILN_MAP_OP_OPEN, &id, 0, KILN_MAP_SCREEN_MENU_TAB) == KILN_ERR_UNAVAILABLE,
          "map.tabs off for the session: SWITCH_TAB and OPEN as the menu tab refuse UNAVAILABLE");
    CHECK((s.flags & KILN_MAP_STATE_OPEN) && s.screen == KILN_MAP_SCREEN_STANDALONE && !closed_view(),
          "the M map still shows (its live HUD is Map): not closed for want of the tab read");
    g_ui = Ui{kInGame};
    g_ui.minimap = true;
    frame(g);
    CHECK(!(state_now().flags & KILN_MAP_STATE_OPEN) && closed_view(), "back on the HUD with the minimap: not open");

    // an OPEN as the menu tab waiting for the menu's tab read when it goes off: UNAVAILABLE, not NOT_SEEN frames later
    reset();
    ready();
    g_ui = Ui{kInGame};
    frame(g);
    CHECK(ask(KILN_MAP_OP_OPEN, &waiting, 0, KILN_MAP_SCREEN_MENU_TAB) == KILN_OK, "OPEN as the menu tab from the HUD");
    frame(g);
    CHECK(toggles.size() == 1 && toggles[0].type == kMenu && ended.empty(), "(the toggle is asked)");
    tabs_off_after_fault();
    drop_mid(0x5000);
    g_ui = Ui{kMenu, true, kTabCrafting};
    frame(g);
    CHECK(ended.size() == 1 && ended[0].r.id == waiting && ended[0].r.why == KILN_MAP_WHY_UNAVAILABLE &&
              g_ui.tab == kTabCrafting,
          "the tab read went off before the menu's first frame: that OPEN ends UNAVAILABLE, the menu keeps its tab");

    // the close decision: CLOSE off; the map screen's draw counts from the map-tab read to the frame's end
    reset();
    ready();
    g_ui = Ui{kMap, true, kTabMap};
    frame(g);
    s = state_now();
    CHECK(ask(KILN_MAP_OP_CLOSE, &waiting, s.generation) == KILN_OK, "a CLOSE waits on the M map");
    close_off_after_fault();
    drop_mid(0x4000);
    ended.clear();
    g_ui.minimap_late = true;  // a minimap after the menu: no close decision ends the map screen's span now
    frame(g);
    s = state_now();
    CHECK(ended.size() == 1 && ended[0].r.id == waiting && ended[0].r.why == KILN_MAP_WHY_UNAVAILABLE &&
              !(s.ops & (1u << KILN_MAP_OP_CLOSE)) && ask(KILN_MAP_OP_CLOSE, &id) == KILN_ERR_UNAVAILABLE,
          "the close decision faulted: the waiting CLOSE ends UNAVAILABLE, new ones refuse, map.close off");
    KilnMapView v{};
    v.size = sizeof v;
    map_table()->view(&v);
    CHECK((s.flags & KILN_MAP_STATE_OPEN) && (v.flags & KILN_MAP_VIEW_OPEN) && v.map_x == -400 && v.zoom == 0.25f,
          "the M map still shows with its own numbers: a minimap drawing after it does not replace them");
    g_ui = Ui{kInGame};
    g_ui.minimap = true;
    frame(g);
    CHECK(!(state_now().flags & KILN_MAP_STATE_OPEN) && closed_view(), "the HUD with the minimap: not open");
}

// ---- centre and zoom (map-178-center) ----

void centre_on() {
    FakeGame g;
    zoom_view(g);
    uint64_t id = 0;
    reset();
    ready();
    g_ui = Ui{kMap, true, kTabMap};
    frame(g);
    KilnMapState s = state_now();
    CHECK(s.zoom_steps == 4 && s.zoom_step == 2 && (s.flags & KILN_MAP_STATE_ZOOM),
          "the map shows: 4 zoom steps, game index 1 (scale 2) is Kiln's step 2 (0 the widest: 0.5, 1, 2, 4)");
    CHECK(center(&id, 4000, 3000, -1, s.generation) == KILN_OK && id, "CENTER on (4000, 3000) of this screen: asked");
    CHECK(focuses.empty(), "nothing before a UI frame");
    frame(g);
    CHECK(focuses.size() == 1 && focuses[0].fn == 0x8000 && focuses[0].view == reinterpret_cast<uintptr_t>(g.view) &&
              focuses[0].x == 4000.0f && focuses[0].y == 10240.0f - 3000.0f && !focuses[0].cursor,
          "the map's own focus, from the map's frame, on the map's metres (x, depth - z), the cursor left alone");
    CHECK(ended.size() == 1 && ended[0].r.status == KILN_MAP_DONE && ended[0].r.op == KILN_MAP_OP_CENTER,
          "DONE after the frame (%s)", ended.empty() ? "" : ended[0].r.reason);
    CHECK(zoom_index == 1 && g.view[zl.mode] == 0, "no zoom_step: the zoom is the player's (index and mode untouched)");

    // with a zoom step: the zoom buttons' own writes
    ended.clear();
    center(&id, 100, 200, 3);
    frame(g);
    int64_t t = 0;
    float from = 0;
    std::memcpy(&t, g.view + zl.time, sizeof t);
    std::memcpy(&from, g.view + zl.from, sizeof from);
    CHECK(focuses.size() == 2 && zoom_index == 0 && g.view[zl.mode] == 1 && from == 0.25f && t == kUiNow,
          "zoom step 3 (the closest, scale 4 = game index 0): the index, step mode, the zoom it starts from (0.25) and "
          "the focus's UI time as the animation's start");
    CHECK(ended.size() == 1 && ended[0].r.status == KILN_MAP_DONE && std::string(ended[0].r.reason).find("zoom") !=
              std::string::npos,
          "DONE, it says the zoom (%s)", ended.empty() ? "" : ended[0].r.reason);
    frame(g);
    CHECK(state_now().zoom_step == 3, "the state reads the new step");

    // a step past the closest: clamped to the game's own limit; the step already shown: nothing written
    ended.clear();
    zoom_index = 2;
    g.view[zl.mode] = 0;
    center(&id, 100, 200, 99);
    frame(g);
    CHECK(zoom_index == 0 && ended.size() == 1 && std::string(ended[0].r.reason).find("closest") != std::string::npos,
          "zoom step 99: clamped to the closest (%s)", ended.empty() ? "" : ended[0].r.reason);
    ended.clear();
    FakeGame::put(g.view, static_cast<size_t>(zl.time), int64_t{5});
    center(&id, 100, 200, 3);
    frame(g);
    std::memcpy(&t, g.view + zl.time, sizeof t);
    CHECK(zoom_index == 0 && g.view[zl.mode] == 1 && t == 5 && ended.size() == 1 && ended[0].r.status == KILN_MAP_DONE,
          "the step that shows already (step mode): nothing written to the zoom, DONE");
    ended.clear();
    g.view[zl.mode] = 0;  // the player's wheel since: the index nearest a free zoom
    center(&id, 100, 200, 3);
    frame(g);
    std::memcpy(&t, g.view + zl.time, sizeof t);
    CHECK(zoom_index == 0 && g.view[zl.mode] == 1 && t == kUiNow,
          "the same index under the wheel's free zoom: step mode again, the zoom lands on the step");

    // outside the map: clamped to its edges (the game keeps its view on the map too)
    ended.clear();
    center(&id, -50, 20000);
    frame(g);
    CHECK(!focuses.empty() && focuses.back().x == 0.0f && focuses.back().y == 0.0f && ended.size() == 1 &&
              std::string(ended[0].r.reason).find("edge") != std::string::npos,
          "(-50, 20000) on a 10240 m map: the focus on (0, 0) (x 0, z 10240), the result says so (%s)",
          ended.empty() ? "" : ended[0].r.reason);

    // the menu's map tab: the same map, the same focus
    reset();
    ready();
    g_ui = Ui{kMenu, true, kTabMap};
    frame(g);
    center(&id, 5120, 5120);
    frame(g);
    CHECK(focuses.size() == 1 && ended.size() == 1 && ended[0].r.status == KILN_MAP_DONE, "the in-game menu's map tab too");
}

void centre_refusals() {
    FakeGame g;
    zoom_view(g);
    uint64_t id = 0;
    reset();
    ready();
    CHECK(center(&id, std::nan(""), 0) == KILN_ERR_INVALID_ARGUMENT && id == 0, "a NaN position: invalid");
    CHECK(center(&id, 0, HUGE_VAL) == KILN_ERR_INVALID_ARGUMENT, "an infinite one: invalid");
    CHECK(center(&id, 0, 0, -2) == KILN_ERR_INVALID_ARGUMENT, "a zoom step below -1: invalid");
    this_thread = 5;
    CHECK(center(&id, 0, 0) == KILN_ERR_WRONG_THREAD && id == 0, "another thread: wrong thread");
    this_thread = ui_thread;

    // not open: the menu on another tab
    g_ui = Ui{kMenu, true, kTabInventory};
    frame(g);
    center(&id, 10, 10);
    frame(g);
    CHECK(focuses.empty() && ended.size() == 1 && ended[0].r.why == KILN_MAP_WHY_NOT_OPEN, "the map not shown: NOT_OPEN");
    // stale screen and session
    reset();
    ready();
    g_ui = Ui{kMap, true, kTabMap};
    frame(g);
    const uint64_t old = state_now().generation;
    g_ui.tab = kTabJournal;
    frame(g);
    g_ui.tab = kTabMap;
    frame(g);
    center(&id, 10, 10, -1, old);
    frame(g);
    CHECK(focuses.empty() && ended.size() == 1 && ended[0].r.why == KILN_MAP_WHY_STALE_SCREEN,
          "a handle of an earlier showing: STALE_SCREEN, no focus");
    ended.clear();
    center(&id, 10, 10, -1, 0, 2);
    frame(g);
    CHECK(focuses.empty() && ended.size() == 1 && ended[0].r.why == KILN_MAP_WHY_STALE_SESSION, "another session: STALE_SESSION");
    // closing (the player's Escape)
    reset();
    ready();
    g_ui = Ui{kMap, true, kTabMap, true};
    frame(g);
    g_ui.bl = false;
    center(&id, 10, 10);
    frame(g);
    CHECK(focuses.empty() && ended.size() == 1 && ended[0].r.why == KILN_MAP_WHY_CLOSING, "a closing map: CLOSING");
    // The HUD changes in the very frame that would act: no completed frame has published the new generation yet.
    reset();
    ready();
    zoom_view(g);
    g_ui = Ui{kMap, true, kTabMap};
    frame(g);
    const uint64_t before_hud_change = state_now().generation;
    center(&id, 10, 10, 0, before_hud_change, fake::client.session);
    g_ui.hud = kMenu;
    frame(g);
    CHECK(focuses.empty() && zoom_index == 1 && ended.size() == 1 &&
              ended[0].r.why == KILN_MAP_WHY_STALE_SCREEN && state_now().generation != before_hud_change,
          "the HUD changes before CENTER's draw: STALE_SCREEN before focus or zoom, even before publication");
    // a fault in the game's focus: off for the session
    reset();
    ready();
    g_ui = Ui{kMap, true, kTabMap};
    frame(g);
    focus_faults = true;
    center(&id, 10, 10, 0);
    frame(g);
    CHECK(ended.size() == 1 && ended[0].r.why == KILN_MAP_WHY_UNAVAILABLE && zoom_index == 1 &&
              !(state_now().ops & (1u << KILN_MAP_OP_CENTER)) && center(&id, 0, 0) == KILN_ERR_UNAVAILABLE,
          "the focus faulted: UNAVAILABLE, the zoom untouched, centring off for the session");
}

void centre_availability() {
    FakeGame g;
    zoom_view(g);
    uint64_t id = 0;
    // map.zoom off: centring stays, a zoom step is refused, the state has no steps
    reset();
    unqualified.insert("map.zoom");
    ready();
    KilnMapState s = state_now();
    CHECK((s.ops & (1u << KILN_MAP_OP_CENTER)) && !(s.flags & KILN_MAP_STATE_ZOOM) &&
              std::string(s.reason).find("map.zoom") != std::string::npos,
          "map.zoom unqualified: CENTER on, no ZOOM flag, the reason says why (%s)", s.reason);
    CHECK(center(&id, 0, 0, 1) == KILN_ERR_UNAVAILABLE && center(&id, 0, 0) == KILN_OK,
          "a zoom step: unavailable; without one: taken");
    g_ui = Ui{kMap, true, kTabMap};
    frame(g);
    s = state_now();
    CHECK(s.zoom_step == -1 && s.zoom_steps == 0 && zoom_index == 1 && focuses.size() == 1,
          "the map shows: no steps read, the focus done, the zoom untouched");
    // map.center off
    reset();
    unqualified.insert("map.center");
    ready();
    s = state_now();
    CHECK(!(s.ops & (1u << KILN_MAP_OP_CENTER)) && std::string(s.reason).find("map.center") != std::string::npos &&
              center(&id, 0, 0) == KILN_ERR_UNAVAILABLE,
          "map.center unqualified: CENTER unavailable with its reason (%s)", s.reason);
    // Missing current-HUD captures disable only centring, not the existing control operations.
    reset();
    fake::constants.erase("ui/play.hud_screen");
    ready();
    s = state_now();
    CHECK(!(s.ops & (1u << KILN_MAP_OP_CENTER)) && (s.ops & (1u << KILN_MAP_OP_CLOSE)) &&
              std::string(s.reason).find("HUD") != std::string::npos,
          "a missing live-HUD capture: CENTER off with its reason, CLOSE stays available");
    reset();
    ready();
    g_ui = Ui{kMap, true, kTabMap};
    frame(g);
    center(&id, 10, 10, 0, state_now().generation);
    fake::unreadable.insert(reinterpret_cast<uintptr_t>(g.sys + 0x80));
    frame(g);
    fake::unreadable.clear();
    CHECK(focuses.empty() && ended.size() == 1 && ended[0].r.why == KILN_MAP_WHY_UNAVAILABLE,
          "an unreadable live-HUD chain: UNAVAILABLE before focus or zoom");
    // a zoom layout that looks wrong (the steps would run past their count byte): zoom off
    reset();
    fake::constants["map/view.steps"] = zl.step_count;
    ready();
    CHECK(!(state_now().flags & KILN_MAP_STATE_ZOOM) && (state_now().ops & (1u << KILN_MAP_OP_CENTER)),
          "zoom fields that look wrong: zoom off, centring on");
    fake::constants["map/view.steps"] = zl.steps;
    // a view whose count byte is out of range (not a measured map): no steps, a zoom step leaves the zoom alone
    reset();
    ready();
    zoom_view(g, 9);
    g_ui = Ui{kMap, true, kTabMap};
    frame(g);
    center(&id, 10, 10, 2);
    frame(g);
    CHECK(state_now().zoom_steps == 0 && zoom_index == 1 && ended.size() == 1 && ended[0].r.status == KILN_MAP_REFUSED &&
              ended[0].r.why == KILN_MAP_WHY_UNAVAILABLE && focuses.empty(),
          "9 steps in a 5-step array: no steps; CENTER with a zoom step refused UNAVAILABLE before anything moved");
    // one step only: the game's buttons do nothing, so neither does Kiln (the focus still happens)
    reset();
    ready();
    zoom_view(g, 1);
    g_ui = Ui{kMap, true, kTabMap};
    frame(g);
    center(&id, 10, 10, 0);
    frame(g);
    CHECK(zoom_index == 1 && g.view[zl.mode] == 0 && focuses.size() == 1 && ended.size() == 1 &&
              ended[0].r.status == KILN_MAP_DONE,
          "a map with one zoom step: the focus done, the zoom left alone");
    zoom_view(g);
}

// 26430625's view block: the same focus and zoom buttons, the zoom's fields 0x28 further on
void centre_old_layout() {
    const ZoomLayout keep = zl;
    zl.index = 0x258, zl.mode = 0x250, zl.from = 0x238;
    FakeGame g;
    zoom_view(g);
    uint64_t id = 0;
    reset();
    ready();
    g_ui = Ui{kMap, true, kTabMap};
    frame(g);
    center(&id, 4000, 3000, 0);
    frame(g);
    float from = 0;
    std::memcpy(&from, g.view + zl.from, sizeof from);
    CHECK(focuses.size() == 1 && zoom_index == 3 && g.view[zl.mode] == 1 && from == 0.25f && ended.size() == 1 &&
              ended[0].r.status == KILN_MAP_DONE,
          "client 26430625's layout: the focus, and zoom step 0 (the widest: scale 0.5 = game index 3) in its fields");
    zl = keep;
    measured();
}

// The map-178 review: the control's mids (GameUiFrame's insertion point among them) go in on kiln.ui's post-frame UI
// tick, never on the thread that first touches kiln.map; requests made while they wait are taken and acted on after.
void hooks_on_the_ui_tick() {
    FakeGame g;
    uint64_t id = 0;
    reset();
    this_thread = 5;  // a worker thread touches kiln.map first
    KilnResult rc;
    KilnMapState s = state_now(&rc);
    const uint32_t want = (1u << KILN_MAP_OP_CLOSE) | (1u << KILN_MAP_OP_OPEN) | (1u << KILN_MAP_OP_SWITCH_TAB);
    CHECK(rc == KILN_OK && (s.ops & want) == want && fake::raws.empty() && fake::mids.empty(),
          "the first state() on another thread: the planned operations, nothing hooked");
    this_thread = ui_thread;
    g_ui = Ui{kInGame};
    CHECK(ask(KILN_MAP_OP_OPEN, &id, 0, KILN_MAP_SCREEN_STANDALONE) == KILN_OK && id,
          "OPEN while the hooks wait for the tick: taken");
    fake::tick();
    CHECK(mid_at(0x4000) && mid_at(0x5000) && mid_at(0x6000) && fake::hooks_outside_tick == 0,
          "the tick (GameUiFrame has returned) puts the close, tab and insertion mids in, nothing outside it");
    frame(g);
    CHECK(toggles.size() == 1 && toggles[0].type == kMap, "the request made before is acted on in the next frame");

    reset();
    fake::hook_result = KILN_ERR_UNAVAILABLE;
    state_now();
    g_ui = Ui{kInGame};
    ask(KILN_MAP_OP_CLOSE, &id, 0, 0, 0, 0, 9, &g);
    CHECK(ended.empty(), "(set up: a CLOSE waits for the install)");
    fake::tick();
    fake::hook_result = KILN_OK;
    CHECK(ended.size() == 1 && ended[0].r.status == KILN_MAP_REFUSED && ended[0].r.why == KILN_MAP_WHY_UNAVAILABLE &&
              ended[0].user == &g,
          "an install refused at the tick: the waiting request ends UNAVAILABLE there (%s)",
          ended.empty() ? "" : ended[0].r.reason);
    CHECK(state_now(&rc).ops == 0 && rc == KILN_ERR_UNAVAILABLE && ask(KILN_MAP_OP_CLOSE, &id) == KILN_ERR_UNAVAILABLE,
          "and kiln.map is unavailable from then on");
}

// A control mid can fail independently while both frame links install. Its pre-tick requests must not wait for
// NOT_SEEN (or report NOT_OPEN), and the operations whose hooks installed must remain queued and usable.
void individual_hook_failures_end_waiters() {
    FakeGame g;
    zoom_view(g);
    const uint32_t ops[] = {KILN_MAP_OP_CLOSE, KILN_MAP_OP_OPEN, KILN_MAP_OP_SWITCH_TAB};
    const uintptr_t sites[] = {0x4000, 0x6000, 0x5000};
    for (size_t i = 0; i < 3; ++i) {
        reset();
        fake::refused_mid = sites[i];
        state_now();
        uint64_t failed = 0, unaffected = 0;
        CHECK(ask(ops[i], &failed, 0, KILN_MAP_SCREEN_STANDALONE, KILN_MAP_TAB_MAP) == KILN_OK &&
                  center(&unaffected, 10, 10) == KILN_OK,
              "a request for op %u and an unaffected CENTER queue before the tick", ops[i]);
        uint64_t dependent = 0, open_menu_dep = 0;
        const size_t refused = ops[i] == KILN_MAP_OP_SWITCH_TAB ? 3 : (ops[i] == KILN_MAP_OP_OPEN ? 2 : 1);
        if (ops[i] == KILN_MAP_OP_SWITCH_TAB)
            CHECK(ask(KILN_MAP_OP_OPEN, &dependent, 0, KILN_MAP_SCREEN_MENU_TAB) == KILN_OK,
                  "OPEN as a menu tab also queues while the tab hook is planned");
        if (ops[i] == KILN_MAP_OP_OPEN || ops[i] == KILN_MAP_OP_SWITCH_TAB)
            CHECK(ask(KILN_MAP_OP_OPEN_MENU, &open_menu_dep, 0, KILN_MAP_SCREEN_MENU_TAB, KILN_MAP_TAB_INVENTORY) == KILN_OK,
                  "OPEN_MENU also queues while both open and tab hooks are planned");
        fake::tick();
        CHECK(ended.size() == refused && ended[0].r.id == failed && ended[0].r.why == KILN_MAP_WHY_UNAVAILABLE &&
                  state_now().pending == 1 && !(state_now().ops & (1u << ops[i])),
              "op %u's mid refused independently: its waiter ends UNAVAILABLE at the tick, CENTER stays", ops[i]);
        if (dependent)
            CHECK(ended[1].r.id == dependent && ended[1].r.why == KILN_MAP_WHY_UNAVAILABLE,
                  "a failed tab hook also ends the queued OPEN as a menu tab UNAVAILABLE before any toggle");
        if (open_menu_dep)
            CHECK(ended.back().r.id == open_menu_dep && ended.back().r.why == KILN_MAP_WHY_UNAVAILABLE &&
                      !(state_now().ops & (1u << KILN_MAP_OP_OPEN_MENU)),
                  "a failed open or tab hook also ends the queued OPEN_MENU UNAVAILABLE and drops its bit");
        g_ui = Ui{kMap, true, kTabMap};
        frame(g);
        CHECK(ended.size() == refused + 1 && ended.back().r.id == unaffected && ended.back().r.status == KILN_MAP_DONE &&
                  focuses.size() == 1 && state_now().pending == 0,
              "op %u off: the unaffected CENTER still succeeds once", ops[i]);
    }
}

void run() {
    install();
    abi_and_availability();
    arguments_and_threads();
    state_and_generations();
    close_normal();
    close_returns_to_another_screen();
    close_waits_for_the_mouse();
    close_refusals();
    switch_tabs();
    open_map();
    open_on_tab();
    minimap_is_not_the_map();
    minimap_without_the_tab_read();
    the_rule_is_logged_once();
    menu_mids_go_off_after_a_fault();
    hooks_on_the_ui_tick();
    individual_hook_failures_end_waiters();
    centre_on();
    centre_refusals();
    centre_availability();
    centre_old_layout();
}
}  // namespace ctl
