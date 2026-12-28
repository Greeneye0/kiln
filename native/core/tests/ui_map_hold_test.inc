// SPDX-License-Identifier: MIT
// Host tests of kiln.map since 1.0 (kiln#453 points 1, 4, 6, 7 and 8: src/services/ui_map_hold.cpp, ui_map_look.cpp,
// ui_map_reads.cpp), included by ui_map_test.cpp after the control's and the layers' tests (their fakes: the UI frame, the
// thread, the qualification). One fake UI frame does what the game's map screen does, in its order: ui/MapInput (the
// view's update, a click on a free place, a selected marker's menu), the map's draw with its hit test and a marker's own
// click, the hover card with its texts, the unexplored area, the terrain and the arrows.

namespace hld {
constexpr uintptr_t kViewport = 0xb100, kTexts = 0xb200, kFogColour = 0xb300, kFogQuad = 0xb400, kTerrain = 0xb500,
                    kTerrainSkip = 0xb580, kArrow = 0xb600, kPlayers = 0xb700, kHover = 0x9000;
constexpr size_t kView = 8, kMenu = 0xf8, kSelected = 0x542e8, kPlace = 0x38, kAnchor = 0xe0, kTip = 0x28;
constexpr size_t kPress = 0x64, kGlide = 0x158, kSize = 160, kClick = 0x28, kMapSize = 0x38;  // the last two in the view block
constexpr size_t kCaps[4] = {0x40, 0x80, 0xc0, 0x100};
constexpr size_t kFilterList = 0x200, kFilterCount = 0x340;
constexpr uint32_t kRed = 0x111, kBlue = 0x222;

struct Game {
    alignas(16) uint8_t screen[0x54300] = {};
    alignas(16) uint8_t play[0x400] = {};
    alignas(16) uint8_t state[16] = {};
    alignas(16) uint8_t view2[0x270] = {};  // another pan-and-zoom view's block
    alignas(16) uint8_t entries[4][8 * kSize] = {};
    uintptr_t data = 0;
    // this frame's input
    bool press = false, release = false, map = true, other_view = false, menu_head = false;
    int click = -1, cursor = -1;  // an entry of the first list: clicked, under the cursor
    // what the game did
    uint32_t suppress = 9, updates = 0, cards = 0;
    uintptr_t card_entry = 0;  // the entry the last frame's card was about
    float pan = 0;
    bool moved = false;
    std::string title = "The Ember Vault", text = "2 quests";
    float fog[3] = {};
    uint32_t quad = 0, arrow[2] = {};
    uint64_t terrain_rip = 0;
};
Game* g_h = nullptr;
int writes = 0, write_fail_at = 0;  // write_fail_at: that write from now fails, 0 none
bool players_fault = false;
uint64_t players_rows = 0;
uint64_t frame_no = 3000;

template <typename T>
void put(uint8_t* b, size_t off, T v) { std::memcpy(b + off, &v, sizeof v); }
template <typename T>
T get(const uint8_t* b, size_t off) {
    T v;
    std::memcpy(&v, b + off, sizeof v);
    return v;
}
uintptr_t entry_at(int i, int list = 0) { return reinterpret_cast<uintptr_t>(g_h->entries[list] + i * kSize); }
void entry(int list, int i, uint32_t type, uint32_t marker, double x, double z) {
    uint8_t* e = g_h->entries[list] + i * kSize;
    std::memset(e, 0, kSize);
    put(e, 8, marker);
    put(e, 0x10, hov::fixed(x));
    put(e, 0x18, hov::fixed(12));
    put(e, 0x20, hov::fixed(z));
    put(e, 0x30, type);
    put(e, 0x38, uint32_t{0x77});
}
void entries_in(int list, uint64_t n) {
    put(g_h->play, kCaps[list] - 16, reinterpret_cast<uintptr_t>(g_h->entries[list]));
    put(g_h->play, kCaps[list] - 8, n);
    put(g_h->play, kCaps[list], uint64_t{8});
}

struct Text {
    const char* p;
    uint64_t n;
};
void fake_viewport(void* view, void* action, uint8_t suppress) {
    auto* v = static_cast<uint8_t*>(view);
    uint16_t a = 0;
    ++g_h->updates;
    g_h->suppress = suppress;
    if (g_h->press) {  // a press edge
        v[kPress] = v[kPress + 4] = 1;
        g_h->moved = false;
    } else if (v[kPress] && !g_h->release) {  // while it is down the map follows the mouse
        g_h->pan += 10;
        g_h->moved = true;
    }
    if (g_h->release && v[kPress]) {  // let go without a move on a free place: a click
        a = g_h->moved ? 0 : 5;
        v[kPress] = 0;
    }
    std::memcpy(action, &a, sizeof a);
}
void fake_texts(const void*, void* title, void* text, void*) {
    ++g_h->cards;
    const Text t{g_h->title.data(), g_h->title.size()}, x{g_h->text.data(), g_h->text.size()};
    std::memcpy(title, &t, sizeof t);
    std::memcpy(text, &x, sizeof x);
}
template <typename F>
F hooked(uintptr_t target, F game) {  // the first link when Kiln hooked the function, else the game's own
    for (auto& r : fake::raws)
        if (r.target == target) {
            *r.original = reinterpret_cast<void*>(game);
            return reinterpret_cast<F>(r.fn);
        }
    return game;
}
bool raw_in(uintptr_t target) {
    return std::any_of(fake::raws.begin(), fake::raws.end(), [target](const fake::Raw& r) { return r.target == target; });
}
void texts(uintptr_t e) {
    Text t{}, x{};
    hooked(kTexts, &fake_texts)(reinterpret_cast<const void*>(e), &t, &x, nullptr);
}

void draw_look() {
    const float grey = 0.16862745f;
    for (float& f : g_h->fog) f = grey;
    g_h->quad = 0xffffffff;
    g_h->arrow[0] = g_h->arrow[1] = 0xffffffff;
    g_h->terrain_rip = kTerrain;
    if (KilnMidFn m = ctl::mid_at(kFogColour)) {
        KilnRegisters r{};
        r.rax = reinterpret_cast<uintptr_t>(g_h->fog);
        m(&r, nullptr);
    }
    if (KilnMidFn m = ctl::mid_at(kFogQuad)) {
        KilnRegisters r{};
        r.rbp = reinterpret_cast<uintptr_t>(&g_h->quad) - 0x10;
        m(&r, nullptr);
    }
    if (KilnMidFn m = ctl::mid_at(kTerrain)) {
        KilnRegisters r{};
        r.rip = kTerrain;
        m(&r, nullptr);
        g_h->terrain_rip = r.rip;
    }
    for (int i = 0; i < 2; ++i)  // row 0: this player
        if (KilnMidFn m = ctl::mid_at(kArrow)) {
            uint8_t rows[2][0x40] = {{1}, {0}};
            KilnRegisters r{};
            r.r14 = reinterpret_cast<uintptr_t>(rows);
            r.rdi = static_cast<uint64_t>(i) * 0x40;
            r.rbp = reinterpret_cast<uintptr_t>(&g_h->arrow[i]) - 0x34;
            m(&r, nullptr);
        }
}

void inner(void*, void*) {
    ++fake::frame_calls;
    uint8_t* s = g_h->screen;
    if (g_h->other_view) {  // another pan-and-zoom view of the game's
        uint16_t action = 0;
        hooked(kViewport, &fake_viewport)(g_h->view2, &action, 0);
    }
    if (g_h->map) {
        // ui/MapInput
        uint16_t action = 0;
        hooked(kViewport, &fake_viewport)(g_game->view, &action, 0);
        if (!s[kMenu]) {
            if (action == 5 && !get<uintptr_t>(s, kTip)) put(s, kSelected, reinterpret_cast<uintptr_t>(s + kPlace));
            if (get<uintptr_t>(s, kSelected)) s[kMenu] = 3;
        }
        // the draw: while nothing is selected, the last click becomes the free place
        float click[2] = {}, size[2] = {};
        std::memcpy(click, g_game->view + kClick, sizeof click);
        std::memcpy(size, g_game->view + kMapSize, sizeof size);
        if (!get<uintptr_t>(s, kSelected) && click[0] > 0 && click[1] > 0) {
            put(s + kPlace, 0x10, hov::fixed(click[0]));
            put(s + kPlace, 0x20, hov::fixed(size[1] - click[1]));
        }
        // its hit test, a marker's own click
        ctl::read_map_tab();
        if (DrawHook d = draw_hook()) d(g_game->scope_scaled, g_game->view);
        put(s, kTip, g_h->cursor >= 0 ? entry_at(g_h->cursor) : uintptr_t{0});
        if (g_h->click >= 0 && !s[kMenu]) put(s, kSelected, entry_at(g_h->click));
        if (KilnMidFn m = ctl::mid_at(kHover)) {
            KilnRegisters r{};
            r.rcx = reinterpret_cast<uintptr_t>(s);
            m(&r, nullptr);
        }
        g_h->card_entry = get<uintptr_t>(s, kTip);
        if (g_h->card_entry) texts(g_h->card_entry);
        if (g_h->menu_head) {  // the same function fills a menu's head, after the card
            const std::string t = g_h->title;
            g_h->title = "menu";
            texts(entry_at(0));
            g_h->title = t;
        }
        draw_look();
    }
    fake::screen.hud_screen = g_h->map ? ctl::kMap : ctl::kInGame;
}
void frame(FakeGame& g) {
    g_game = &g;
    fake::screen.frame = ++frame_no;
    g_h->data = reinterpret_cast<uintptr_t>(g_h->state);
    g_h->state[0] = static_cast<uint8_t>(fake::screen.ui_state);
    put(g_h->state, 8, reinterpret_cast<uintptr_t>(g_h->play));
    g_h->play[0] = g_h->map ? ctl::kMap : ctl::kInGame;
    put(g_h->screen, kView, reinterpret_cast<uintptr_t>(g.view));
    FakeGame::put(g.sys, 0x80, reinterpret_cast<uintptr_t>(&g_h->data));
    for (auto& r : fake::raws)
        if (r.target == 0x1000) *r.original = reinterpret_cast<void*>(&inner);
    frame_hook()(g.sys10(), nullptr);
    g_h->press = g_h->release = false;
    g_h->click = -1;
}

// A whole drag (press, one frame of moving, let go): how far the map went.
float drag(FakeGame& g) {
    const float before = g_h->pan;
    g_h->press = true;
    frame(g);
    frame(g);
    g_h->release = true;
    frame(g);
    return g_h->pan - before;
}

bool fake_players(uintptr_t fn, uintptr_t a, uintptr_t, uint64_t*) {
    if (fn != kPlayers || players_fault) return false;
    // the source's own list type: clang's UBSan checks that `grow` is called through the type it was declared with
    auto* l = reinterpret_cast<kiln::uivalues::ArrowList*>(a);
    static_assert(offsetof(kiln::uivalues::ArrowList, count) == 8 && offsetof(kiln::uivalues::ArrowList, grow) == 24);
    for (uint64_t i = 0; i < players_rows; ++i) {
        if (l->count == l->capacity && !l->grow(l, static_cast<int64_t>(l->count) + 1, nullptr)) break;
        uint8_t* r = reinterpret_cast<uint8_t*>(l->rows) + l->count++ * 0x40;
        std::memset(r, 0, 0x40);
        r[0] = i == 0;
        const float at[4] = {100.0f + static_cast<float>(i), 20, 300, 1}, off[2] = {6, -4};
        std::memcpy(r + 0x20, at, sizeof at);
        if (i == 2) r[0x38] = 1, std::memcpy(r + 0x30, off, sizeof off);
    }
    return true;
}

decltype(Env::write) old_write = nullptr;
decltype(Env::call_game) old_call = nullptr;
void install() {
    old_write = env().write;
    old_call = env().call_game;
    env().write = [](uintptr_t dst, const void* src, size_t n) {
        ++writes;
        if (write_fail_at && --write_fail_at == 0) return false;
        return old_write(dst, src, n);
    };
    env().call_game = &fake_players;
}
void uninstall() {
    env().write = old_write;
    env().call_game = old_call;
}

void measured() {
    fake::rows.insert({"map.hold", "map.select", "map.card", "map.fog_look", "map.hide_terrain", "map.arrow_tint", "map.filters",
                       "map.players"});
    fake::symbols["ui/MapViewportUpdate"] = kViewport;
    fake::symbols["markers/TooltipTexts"] = kTexts;
    fake::symbols["ui/MapFogColour"] = kFogColour;
    fake::symbols["ui/MapFogQuad"] = kFogQuad;
    fake::symbols["ui/MapTerrainLayer"] = kTerrain;
    fake::symbols["ui/MapTerrainSkip"] = kTerrainSkip;
    fake::symbols["ui/MapArrowDraw"] = kArrow;
    fake::symbols["markers/MapPlayers"] = kPlayers;
    const std::pair<const char*, int64_t> values[] = {
        {"map/screen.view", kView}, {"map/screen.menu", kMenu}, {"map/screen.selected", kSelected},
        {"map/screen.place", kPlace}, {"map/screen.anchor", kAnchor}, {"map/view.press", kPress},
        {"map/view.press_last", kPress + 4}, {"map/view.glide", kGlide}, {"map/view.frame", 0x1c0},
        {"map/view.pivot", 0x188}, {"map/view.pan", 0x20}, {"markers/main.capacity_offset", kCaps[0]},
        {"markers/custom.capacity_offset", kCaps[1]}, {"markers/special.capacity_offset", kCaps[2]},
        {"markers/labels.capacity_offset", kCaps[3]}, {"markers/list.capacity", 8}, {"markers/entry.size", kSize},
        {"map/fog.grey", 0x3e2cacad}, {"map/fog.quad", 0x10}, {"map/arrow.colour", 0x34},
        {"map/filters.count", kFilterCount}, {"map/filters.list", kFilterList}, {"map/filter.on", 5}};
    for (const auto& [name, v] : values) fake::constants[name] = v;
}
// The map open with three markers: red 1 at (100, 200), red 2 at (300, 200), blue 3 at (120, 210) in another list.
void fill() {
    *g_h = Game{};
    entry(0, 0, kRed, 1, 100, 200);
    entry(0, 1, kRed, 2, 300, 200);
    entry(1, 0, kBlue, 3, 120, 210);
    entries_in(0, 2);
    entries_in(1, 1);
    entries_in(2, 0);
    entries_in(3, 0);
}
void reset(FakeGame& g, void (*change)() = nullptr) {
    ctl::reset();
    measured();
    fill();
    ctl::zoom_view(g);
    writes = write_fail_at = 0;
    players_fault = false;
    players_rows = 3;
    fake::rows_off.clear();
    if (change) change();
    ctl::ready();
}
void hooks_in() { fake::tick(); }

KilnMapHoldInfo info(KilnHandle h, uint32_t kind = KILN_MAP_HOLD_INPUT, KilnResult* rc = nullptr) {
    KilnMapHoldInfo i{};
    i.size = sizeof i;
    i.kind = kind;
    const KilnResult r = map_table()->hold_info(h, &i);
    if (rc) *rc = r;
    return i;
}
KilnMapPick pick(uint32_t type, uint32_t marker, double x, double z, float radius = 5) {
    KilnMapPick p{};
    p.size = sizeof p;
    p.type = type;
    p.marker = marker;
    p.x = x;
    p.z = z;
    p.radius = radius;
    return p;
}
KilnMapSelection selection(KilnResult* rc = nullptr) {
    KilnMapSelection s{};
    s.size = sizeof s;
    const KilnResult r = map_table()->selected(&s);
    if (rc) *rc = r;
    return s;
}
KilnMapCard card(KilnResult* rc = nullptr) {
    KilnMapCard c{};
    c.size = sizeof c;
    const KilnResult r = map_table()->card(&c);
    if (rc) *rc = r;
    return c;
}
KilnMapLookInfo look_info(KilnHandle h = 0, KilnResult* rc = nullptr) {
    KilnMapLookInfo i{};
    i.size = sizeof i;
    const KilnResult r = map_table()->look_info(h, &i);
    if (rc) *rc = r;
    return i;
}

// Without a mod that asks for any of it: none of the new hooks, nothing written.
void nothing_without_a_user() {
    FakeGame g;
    reset(g);
    for (int i = 0; i < 5; ++i) {
        g_h->press = i == 1;
        g_h->cursor = i == 2 ? 0 : -1;
        frame(g);
        fake::tick();
    }
    bool in = raw_in(kViewport) || raw_in(kTexts);
    for (uintptr_t t : {kFogColour, kFogQuad, kTerrain, kArrow}) in = in || ctl::mid_at(t);
    CHECK(!in && writes == 0, "no mod asks: none of the held map's, the card's or the look's hooks is in, nothing is written");
    CHECK(info(0).state == KILN_MAP_HOLD_NONE && look_info().looks == 0 && selection().menu == KILN_MAP_MENU_NONE &&
              !raw_in(kViewport),
          "reading the holds, the looks and the selection hooks nothing either");
}

void hold_the_map() {
    FakeGame g;
    reset(g);
    const KilnMapApi* t = map_table();
    CHECK(t->header.size == KILN_MAP_V7_SIZE && t->hold && t->players, "the table ends after 1.0's players");
    KilnHandle a = 0, b = 0;
    CHECK(t->hold(9, nullptr, &a) == KILN_ERR_NOT_FOUND, "the map closed: no hold");
    CHECK(t->hold(0, nullptr, &a) == KILN_ERR_INVALID_ARGUMENT && t->hold(9, nullptr, nullptr) == KILN_ERR_INVALID_ARGUMENT,
          "hold: an owner and a place for the handle");
    frame(g);
    CHECK(drag(g) == 10 && !g_h->screen[kMenu], "not held: a drag moves the map");
    // a drag that runs already is taken too
    g_h->press = true;
    frame(g);
    CHECK(t->hold(9, nullptr, &a) == KILN_OK && a, "the map open: held");
    CHECK(info(a).state == KILN_MAP_HOLD_WAITING, "before the next map frame: waiting");
    hooks_in();
    CHECK(raw_in(kViewport) && fake::hooks_outside_tick == 0, "the first hold puts the map input's link in, on the UI tick");
    FakeGame::put(g.view, kGlide, 7.0f);
    g_h->pan = 0;
    frame(g);
    CHECK(g_h->pan == 0 && g_h->suppress == 1 && !g.view[kPress] && !g.view[kPress + 4] &&
              get<float>(g.view, kGlide) == 0,
          "held: the running drag and the glide end, the game's update runs without zoom and pad");
    CHECK(info(a).state == KILN_MAP_HOLD_ACTIVE && info(a).frames == 1 && info(a).owner == 9 && info(a).holds == 1,
          "the hold says it acts, for how many map frames and whose it is");
    // a press and its release on a free place
    g_h->press = g_h->release = true;
    frame(g);
    frame(g);
    CHECK(!g_h->screen[kMenu] && !get<uintptr_t>(g_h->screen, kSelected), "held: a click on a free place selects nothing");
    // a marker takes its own click in the draw
    g_h->cursor = 1;
    g_h->click = 1;
    frame(g);
    CHECK(!get<uintptr_t>(g_h->screen, kSelected) && !get<uintptr_t>(g_h->screen, kTip) && g_h->card_entry == entry_at(1),
          "held: a marker's click is taken back after the frame; its hover card was drawn");
    frame(g);
    CHECK(!g_h->screen[kMenu], "and no marker menu opens");
    g_h->cursor = -1;
    // another pan-and-zoom view of the game's
    g_h->other_view = true;
    const float other = drag(g);
    g_h->other_view = false;
    CHECK(other == 10, "another view that uses the same function still pans (only that one)");
    // two holds
    CHECK(t->hold(10, nullptr, &b) == KILN_OK && info(0).holds == 2 && info(0).owner == 10, "a second mod holds it too");
    CHECK(t->hold_remove(b) == KILN_OK && t->hold_remove(b) == KILN_ERR_NOT_FOUND, "ends once");
    CHECK(drag(g) == 0 && info(0).holds == 1, "one of two ended: still held");
    // the button is let go: the drag ends, its release comes in the frames after
    CHECK(t->hold_remove(a) == KILN_OK, "the last hold ends");
    KilnResult rc;
    info(a, 1, &rc);
    CHECK(rc == KILN_ERR_NOT_FOUND && info(0).state == KILN_MAP_HOLD_NONE, "it is gone and nothing holds the map");
    for (uint32_t i = 0; i < KILN_MAP_HOLD_TAIL; ++i) {
        g_h->press = g_h->release = i == 0;
        frame(g);
    }
    CHECK(!g_h->screen[kMenu], "the release right after the last hold clicks nothing");
    CHECK(drag(g) == 10 && g_h->suppress == 0, "after the tail the map takes input again");
    const int quiet = writes;
    frame(g);
    CHECK(writes == quiet, "without a hold nothing is written any more");
}

void late_release() {
    FakeGame g;
    reset(g);
    frame(g);
    KilnHandle a = 0;
    map_table()->hold(9, nullptr, &a);
    hooks_in();
    ctl::held.insert(1);
    g_h->press = true;
    frame(g);
    map_owner_retired(9);
    for (unsigned i = 0; i < KILN_MAP_HOLD_TAIL + 5; ++i) frame(g);
    ctl::held.clear();
    g_h->click = 1;
    g_h->release = true;
    frame(g);
    frame(g);
    CHECK(!g_h->screen[kMenu] && !get<uintptr_t>(g_h->screen, kSelected),
          "the button held beyond unload cannot select a marker on release");
    for (unsigned i = 0; i < KILN_MAP_HOLD_TAIL; ++i) frame(g);
    CHECK(drag(g) == 10, "new input after the release works");
    CHECK(map_table()->hold(10, nullptr, &a) == KILN_OK, "the next mod can hold");
    frame(g);
    fake::ticks += 31000;
    frame(g);
    CHECK(info(0).holds == 0, "a mod that never returns cannot leave the map held without a drag");
    CHECK(map_table()->hold(11, nullptr, &a) == KILN_OK, "held across a world change");
    ++fake::client.session;
    frame(g);
    CHECK(info(0).holds == 0 && g_h->suppress == 0, "input in a replacement world passes through immediately");
}

void hold_and_menus() {
    FakeGame g;
    reset(g);
    frame(g);
    g_h->click = 0;
    frame(g);
    frame(g);
    CHECK(g_h->screen[kMenu] == 3, "a clicked marker's menu is open");
    KilnHandle a = 0;
    map_table()->hold(9, nullptr, &a);
    hooks_in();
    g_h->press = true;
    frame(g);
    CHECK(info(a).state == KILN_MAP_HOLD_WAITING && g_h->suppress == 0 && g_h->screen[kMenu] == 3 &&
              get<uintptr_t>(g_h->screen, kSelected) == entry_at(0),
          "a menu of the map open: it keeps its input and its marker, the hold waits");
    g_h->screen[kMenu] = 0;
    put(g_h->screen, kSelected, uintptr_t{0});
    frame(g);
    frame(g);
    CHECK(info(a).state == KILN_MAP_HOLD_ACTIVE && g_h->suppress == 1, "the menu closed: held");
}

void holds_end() {
    struct Case {
        const char* what;
        void (*act)(FakeGame&);
    };
    const Case cases[] = {
        {"the map closes", [](FakeGame& g) { g_h->map = false; frame(g); }},
        {"another world", [](FakeGame& g) { ++fake::client.session; g_h->map = false; frame(g); }},
        {"the mod ends", [](FakeGame&) { map_owner_retired(9); }},
    };
    for (const Case& k : cases) {
        FakeGame g;
        reset(g);
        frame(g);
        KilnHandle a = 0, p = 0;
        const KilnMapPick red = pick(kRed, 1, 100, 200);
        map_table()->hold(9, nullptr, &a);
        map_table()->hold(9, &red, &p);
        hooks_in();
        frame(g);
        CHECK(info(a).state == KILN_MAP_HOLD_ACTIVE && info(p).state == KILN_MAP_HOLD_ACTIVE, "%s: both act before", k.what);
        k.act(g);
        KilnResult ra, rp;
        info(a, 1, &ra);
        info(p, 1, &rp);
        CHECK(ra == KILN_ERR_NOT_FOUND && rp == KILN_ERR_NOT_FOUND, "%s: the hold and the point end", k.what);
        g_h->map = true;
        for (uint32_t i = 0; i <= KILN_MAP_HOLD_TAIL; ++i) frame(g);
        CHECK(drag(g) == 10 && !g_h->card_entry, "%s: the map pans again and shows no card", k.what);
    }
}

void point_at_a_marker() {
    FakeGame g;
    reset(g);
    const KilnMapApi* t = map_table();
    frame(g);
    KilnHandle p = 0;
    KilnMapPick bad = pick(kRed, 0, 100, 200, 0);
    CHECK(t->hold(9, &bad, &p) == KILN_ERR_INVALID_ARGUMENT, "a point needs a radius");
    bad = pick(kRed, 0, std::nan(""), 200);
    CHECK(t->hold(9, &bad, &p) == KILN_ERR_INVALID_ARGUMENT, "and finite numbers");
    const KilnMapPick red = pick(kRed, 0, 101, 201);
    CHECK(t->hold(9, &red, &p) == KILN_OK, "pointed at");
    hooks_in();
    CHECK(!raw_in(kViewport), "pointing hooks no input");
    FakeGame::put(g.view, 0x1c0, 800.0f);
    FakeGame::put(g.view, 0x1c4, 600.0f);
    frame(g);
    CHECK(g_h->card_entry == entry_at(0) && info(p).state == KILN_MAP_HOLD_ACTIVE,
          "the map's card is the marker's, as if the cursor were on it");
    const float side = 40, x = 100 * 0.25f + 400, y = (10240 - 200) * 0.25f + 300;
    const auto at = get<std::array<float, 4>>(g_h->screen, kAnchor);
    const auto pan = get<std::array<float, 2>>(g.view, 0x20);
    CHECK(std::fabs(at[0] - (x - pan[0] - side / 2)) < .01f && std::fabs(at[1] - (y - pan[1] - side / 2)) < .01f && at[2] == side,
          "the card stands at the marker's place on the screen (%.1f, %.1f)", at[0], at[1]);
    const KilnMapView v = hov::view();
    CHECK((v.flags & KILN_MAP_VIEW_HOVER) && v.hover_marker == 1, "the map view's hovered marker is it");
    CHECK(!get<uintptr_t>(g_h->screen, kTip), "after the frame the game's input finds no marker under the cursor");
    g_h->cursor = 1;
    frame(g);
    CHECK(g_h->card_entry == entry_at(1) && info(p).state == KILN_MAP_HOLD_WAITING,
          "the player's cursor is on another marker: that one's card shows, the point waits");
    CHECK(get<uintptr_t>(g_h->screen, kTip) == entry_at(1), "and Kiln leaves the game's own entry");
    g_h->cursor = -1;
    // the game builds its lists anew: the marker has another place
    entry(0, 0, kBlue, 9, 900, 900);
    entry(0, 1, kRed, 1, 100, 200);
    frame(g);
    CHECK(g_h->card_entry == entry_at(1), "found again at its new place in the list");
    entries_in(0, 0);
    frame(g);
    CHECK(!g_h->card_entry && info(p).state == KILN_MAP_HOLD_WAITING, "not on the map: no card, the point waits");
    entries_in(0, 2);
    for (int i = 0; i < 40; ++i) frame(g);
    CHECK(g_h->card_entry == entry_at(1), "back on the map: shown again");
    // the newest point shows
    KilnHandle q = 0;
    const KilnMapPick blue = pick(kBlue, 3, 120, 210);
    t->hold(10, &blue, &q);
    frame(g);
    CHECK(g_h->card_entry == entry_at(0, 1) && info(q).state == KILN_MAP_HOLD_ACTIVE &&
              info(p).state == KILN_MAP_HOLD_WAITING && info(0, KILN_MAP_HOLD_POINT).owner == 10,
          "of two points the newest shows");
    t->hold_remove(q);
    frame(g);
    CHECK(g_h->card_entry == entry_at(1), "and the older one again after it");
    t->hold_remove(p);
    frame(g);
    CHECK(!g_h->card_entry, "no point: no card");
}

void select_a_marker() {
    FakeGame g;
    reset(g);
    const KilnMapApi* t = map_table();
    uint32_t why = 0;
    const KilnMapPick red = pick(kRed, 0, 299, 200, 50), none = pick(kRed, 0, 5000, 200, 50);
    CHECK(t->select(9, &red, &why) == KILN_ERR_NOT_FOUND && why == KILN_MAP_WHY_NOT_OPEN, "the map closed: not open");
    KilnResult rc;
    selection(&rc);
    CHECK(rc == KILN_ERR_NOT_FOUND, "and no selection to read");
    frame(g);
    CHECK(t->select(9, &none, &why) == KILN_ERR_NOT_FOUND && why == KILN_MAP_WHY_NOT_SEEN, "no such marker: not seen");
    ctl::this_thread = 78;
    CHECK(t->select(9, &red, &why) == KILN_ERR_WRONG_THREAD, "another thread: refused");
    selection(&rc);
    CHECK(rc == KILN_ERR_WRONG_THREAD, "the read too");
    ctl::this_thread = ctl::ui_thread;
    KilnMapSelection s = selection(&rc);
    CHECK(rc == KILN_OK && s.selected.flags == 0 && s.menu == KILN_MAP_MENU_NONE, "nothing selected");
    CHECK(t->select(9, &red, &why) == KILN_OK && why == KILN_MAP_WHY_NONE, "selected");
    s = selection();
    CHECK(s.selected.flags == KILN_MAP_MARKER_FOUND && s.selected.marker == 2 && s.selected.type == kRed &&
              s.selected.x == 300 && s.selected.y == 12 && s.selected.z == 200 && s.selected.name == 0x77,
          "it reads back: the nearest marker of that type");
    frame(g);
    s = selection();
    CHECK(s.menu == KILN_MAP_MENU_MARKER && s.selected.marker == 2, "the map opened its menu at its next input");
    const KilnMapPick first = pick(0, 1, 100, 200);
    CHECK(t->select(9, &first, &why) == KILN_OK && selection().selected.marker == 1, "another one with that menu open");
    CHECK(t->select(9, nullptr, &why) == KILN_OK, "nothing selected any more");
    s = selection();
    CHECK(s.menu == KILN_MAP_MENU_NONE && s.selected.flags == 0, "and its menu closed");
    g_h->screen[kMenu] = 2;
    CHECK(t->select(9, &red, &why) == KILN_ERR_NOT_FOUND && why == KILN_MAP_WHY_BUSY, "the filters are open: busy");
    g_h->screen[kMenu] = 0;
    // a click on a free place
    std::memcpy(g_h->screen + kPlace, g_h->entries[0], kSize);
    put(g_h->screen + kPlace, 0x30, uint32_t{0});  // it has no marker type
    g_h->press = g_h->release = true;
    frame(g);
    s = selection();
    CHECK((s.selected.flags & KILN_MAP_MARKER_PLACE) && s.menu == KILN_MAP_MENU_MARKER, "a free place says it is one");
    fake::unreadable = {entry_at(0) + 0x30};
    put(g_h->screen, kSelected, entry_at(0));
    s = selection(&rc);
    CHECK(rc == KILN_OK && s.selected.flags == 0, "an entry that faults: no selection");
    fake::unreadable.clear();
}

void select_a_place() {
    FakeGame g;
    reset(g);
    const KilnMapApi* t = map_table();
    uint32_t why = 0;
    const KilnMapPick there = pick(0, 0, 640, 480, 0);
    put(g_h->screen + kPlace, 0x30, kBlue);  // the game's own type for a free place
    CHECK(t->select(9, &there, &why) == KILN_ERR_NOT_FOUND && why == KILN_MAP_WHY_NOT_OPEN, "the map closed: not open");
    frame(g);
    KilnHandle h = 0;
    CHECK(t->hold(9, &there, &h) == KILN_ERR_INVALID_ARGUMENT, "a free place has no card to point at");
    const KilnMapPick typed = pick(kRed, 0, 640, 480, 0);
    CHECK(t->select(9, &typed, &why) == KILN_ERR_INVALID_ARGUMENT, "radius 0 with a type is no place");
    for (const auto& [x, z] : {std::pair{-5.0, 480.0}, {640.0, -5.0}, {1e6, 480.0}, {640.0, 1e6}}) {
        const KilnMapPick out = pick(0, 0, x, z, 0);
        CHECK(t->select(9, &out, &why) == KILN_ERR_NOT_FOUND && why == KILN_MAP_WHY_NOT_SEEN, "a place outside the map");
    }
    CHECK(!get<uintptr_t>(g_h->screen, kSelected), "none of them selected anything");
    CHECK(t->select(9, &there, &why) == KILN_OK && why == KILN_MAP_WHY_NONE, "a free place selected");
    KilnMapSelection s = selection();
    CHECK((s.selected.flags & KILN_MAP_MARKER_PLACE) && s.selected.x == 640 && s.selected.z == 480 && s.selected.y == 0,
          "it reads back as the place, where it was asked");
    frame(g);
    frame(g);
    s = selection();
    CHECK(s.menu == KILN_MAP_MENU_MARKER && (s.selected.flags & KILN_MAP_MARKER_PLACE) && s.selected.x == 640,
          "the map opened the place's menu at its next input");
    hooks_in();
    CHECK(t->select(9, nullptr, &why) == KILN_OK, "nothing selected any more");
    frame(g);
    s = selection();
    CHECK(s.menu == KILN_MAP_MENU_NONE && !s.selected.flags && !get<uint64_t>(g_h->screen + kPlace, 0x10),
          "its menu closed, and the place and its click are gone");
    CHECK(t->hold(9, nullptr, &h) == KILN_OK, "held while a place is selected");
    hooks_in();
    frame(g);
    CHECK(t->select(9, &there, &why) == KILN_OK, "select it in a held map");
    frame(g);
    CHECK(selection().selected.x == 640 && selection().menu == KILN_MAP_MENU_MARKER, "the hold does not take it back");
    t->hold_remove(h);
    put(g_h->screen, kSelected, uintptr_t{0});
    g_h->screen[kMenu] = 0;
    put(g_h->screen + kPlace, 0x30, uint32_t{0});
    CHECK(t->select(9, &there, &why) == KILN_ERR_UNAVAILABLE && !get<uintptr_t>(g_h->screen, kSelected),
          "the game takes no place now: nothing selected");
}

void replaced_selection() {
    FakeGame g;
    reset(g);
    frame(g);
    const auto blue = pick(kBlue, 3, 120, 210);
    uint32_t why = 0;
    const KilnMapApi* t = map_table();
    CHECK(t->select(9, &blue, &why) == KILN_OK, "select a pin in the custom list");
    entries_in(1, 0);
    CHECK(!selection().selected.flags, "a readable entry outside the list is not selected");
    frame(g);
    CHECK(!g_h->screen[kMenu] && !get<uintptr_t>(g_h->screen, kSelected), "no menu for the disappeared pin");
    entries_in(1, 1);
    CHECK(t->select(9, &blue, &why) == KILN_OK, "select again");
    entry(1, 0, kRed, 77, 120, 210);
    frame(g);
    CHECK(!g_h->screen[kMenu] && !selection().selected.flags, "no menu for another marker at its old slot");
    entry(1, 0, kBlue, 3, 120, 210);
    put(g_h->entries[1], 0x84, uint32_t{77});
    CHECK(t->select(9, &blue, &why) == KILN_OK, "select a pin by its current handle");
    put(g_h->entries[1], 0x84, uint32_t{78});
    frame(g);
    CHECK(!g_h->screen[kMenu], "a different player's pin in the same place cannot take its menu");
    g_h->screen[kMenu] = 4;
    put(g_h->screen, kSelected, entry_at(0, 1));
    CHECK(t->select(9, nullptr, &why) == KILN_ERR_NOT_FOUND && why == KILN_MAP_WHY_BUSY &&
          get<uintptr_t>(g_h->screen, kSelected) == entry_at(0, 1), "clear never closes the player's pin editor");
    g_h->screen[kMenu] = 0;
    put(g_h->screen, kSelected, uintptr_t{0});
    put(g_h->play, kCaps[1], uint64_t{0});
    entry(1, 0, kRed, 77, 120, 210);
    const auto red = pick(kRed, 77, 120, 210);
    CHECK(t->select(9, &red, &why) == KILN_ERR_NOT_FOUND, "a count beyond the live capacity is refused");
    entries_in(1, 1);
    put(g_h->screen, kSelected, entry_at(0, 1));
    ++fake::client.session;  // after the last draw, before either client received its next UI frame
    KilnResult rc = KILN_OK;
    selection(&rc);
    CHECK(rc == KILN_ERR_NOT_FOUND, "the old screen cannot be read after a session switch");
    CHECK(t->select(9, nullptr, &why) == KILN_ERR_NOT_FOUND && get<uintptr_t>(g_h->screen, kSelected) == entry_at(0, 1),
          "no clear through the previous session's screen");
    CHECK(t->select(9, &red, &why) == KILN_ERR_NOT_FOUND && why == KILN_MAP_WHY_NOT_OPEN,
          "no select through the previous session's screen");
}

void read_the_card() {
    FakeGame g;
    reset(g);
    frame(g);
    KilnResult rc;
    KilnMapCard c = card(&rc);
    CHECK(rc == KILN_OK && c.marker.flags == 0 && !raw_in(kTexts), "the first read asks for the card, nothing is hooked yet");
    hooks_in();
    CHECK(raw_in(kTexts) && !raw_in(kViewport), "the next tick links the card's texts, and only them");
    g_h->cursor = 0;
    frame(g);
    c = card();
    CHECK(c.marker.flags == KILN_MAP_MARKER_FOUND && c.marker.marker == 1 && c.marker.x == 100 &&
              std::string(c.title) == "The Ember Vault" && std::string(c.text) == "2 quests",
          "the card's marker, title and text (%s, %s)", c.title, c.text);
    g_h->menu_head = true;
    frame(g);
    CHECK(std::string(card().title) == "The Ember Vault", "a menu's head from the same function is not the card");
    g_h->cursor = -1;
    frame(g);
    CHECK(card().marker.flags == 0, "no card in this frame, a menu's head is none");
    g_h->menu_head = false;
    g_h->cursor = 0;
    g_h->title = std::string(KILN_MAP_CARD_TITLE - 2, 'a') + "\xc3\xa9z";  // the cut falls inside the e with an accent
    frame(g);
    CHECK(std::string(card().title) == std::string(KILN_MAP_CARD_TITLE - 2, 'a'), "a long title is cut at a whole character");
    g_h->title.clear();
    frame(g);
    CHECK(card().marker.flags == 0, "the game draws no card without a title");
    g_h->title = "x";
    frame(g);
    g_h->map = false;
    frame(g);
    CHECK(card().marker.flags == 0, "the map closed: no card");
    KilnMapCard small{};
    small.size = sizeof small - 1;
    CHECK(map_table()->card(&small) == KILN_ERR_INVALID_ARGUMENT, "a short record is refused");
}

void hold_faults() {
    FakeGame g;
    reset(g);
    frame(g);
    KilnHandle a = 0;
    map_table()->hold(9, nullptr, &a);
    hooks_in();
    write_fail_at = 1;
    g_h->press = true;
    frame(g);
    const KilnMapHoldInfo i = info(0);
    CHECK(i.state == KILN_MAP_HOLD_OFF && i.holds == 0 && std::string(i.reason).find("map.hold") == 0 &&
              std::count(fake::rows_off.begin(), fake::rows_off.end(), "map.hold") == 1,
          "a write that fails: holding is off, once, and says why (%s)", i.reason);
    CHECK(map_table()->hold(9, nullptr, &a) == KILN_ERR_UNAVAILABLE, "a new hold: unavailable");
    CHECK(drag(g) == 10, "the map keeps working");
}

void off_with_reasons() {
    struct Case {
        const char* what;
        void (*change)();
        uint32_t kind;
        const char* says;
    };
    const Case cases[] = {
        {"map.hold not resolved", [] { fake::rows.erase("map.hold"); }, 1, "map.hold did not resolve"},
        {"map.hold not measured", [] { ctl::unqualified.insert("map.hold"); }, 1, "is measured on"},
        {"no input function", [] { fake::symbols.erase("ui/MapViewportUpdate"); }, 1, "ui/MapViewportUpdate"},
        {"the press marks too far apart", [] { fake::constants["map/view.press_last"] = 0x100; }, 1, "press marks"},
        {"no hover read", [] { fake::rows.erase("map.hover"); }, 1, "map.hover is off"},
        {"the hover hook refused", [] { fake::refused_mid = kHover; }, 2, "hover-card read failed"},
        {"map.select not resolved", [] { fake::rows.erase("map.select"); }, 2, "map.select did not resolve"},
        {"a wrong list", [] { fake::constants["markers/main.capacity_offset"] = 4; }, 2, "lists' offsets"},
    };
    for (const Case& k : cases) {
        FakeGame g;
        reset(g, k.change);
        frame(g);
        const KilnMapHoldInfo i = info(0, k.kind);
        KilnHandle h = 0;
        const KilnMapPick red = pick(kRed, 0, 100, 200);
        CHECK(i.state == KILN_MAP_HOLD_OFF && std::string(i.reason).find(k.says) != std::string::npos &&
                  map_table()->hold(9, k.kind == 1 ? nullptr : &red, &h) == KILN_ERR_UNAVAILABLE &&
                  (hov::view().flags & KILN_MAP_VIEW_OPEN),
              "%s: off, the reason says why, the map view stays (%s)", k.what, i.reason);
    }
    FakeGame g;
    reset(g);
    fake::client_side = false;
    KilnHandle h = 0;
    uint32_t n = 0;
    KilnMapLook l{};
    l.size = sizeof l;
    l.flags = KILN_MAP_LOOK_FOG_OPACITY;
    CHECK(info(0).state == KILN_MAP_HOLD_OFF && map_table()->hold(9, nullptr, &h) == KILN_ERR_UNAVAILABLE &&
              map_table()->look_set(9, &l, &h) == KILN_ERR_UNAVAILABLE && look_info().available == 0 &&
              map_table()->filters(nullptr, 0, &n) == KILN_ERR_UNAVAILABLE &&
              map_table()->players(nullptr, 0, &n) == KILN_ERR_UNAVAILABLE,
          "a server: all of it unavailable");
    fake::client_side = true;
}

void looks_of_the_map() {
    FakeGame g;
    reset(g);
    const KilnMapApi* t = map_table();
    frame(g);
    const KilnMapLookInfo game = look_info();
    CHECK(game.available == (KILN_MAP_LOOK_FOG_COLOUR | KILN_MAP_LOOK_FOG_OPACITY | KILN_MAP_LOOK_OWN_ARROW |
                             KILN_MAP_LOOK_OTHER_ARROWS | KILN_MAP_LOOK_TERRAIN) &&
              std::fabs(game.look.fog_red - 0.16862f) < 1e-3f && game.look.fog_opacity == 1 && game.look.flags == 0 &&
              game.look.own_arrow == 0xffffffff,
          "no look: the game's own values read back");
    KilnHandle a = 0, b = 0;
    KilnMapLook l{};
    l.size = sizeof l;
    CHECK(t->look_set(9, &l, &a) == KILN_ERR_INVALID_ARGUMENT, "a look without a part: refused");
    l.flags = KILN_MAP_LOOK_FOG_COLOUR;
    l.fog_red = 1.5f;
    CHECK(t->look_set(9, &l, &a) == KILN_ERR_INVALID_ARGUMENT, "a colour outside 0..1: refused");
    l.fog_red = 1;
    l.fog_green = 0.5f;
    l.fog_blue = 0;
    CHECK(t->look_set(9, &l, &a) == KILN_OK && a, "the unexplored area's colour");
    fake::tick();
    CHECK(ctl::mid_at(kFogColour) && ctl::mid_at(kFogQuad) && !ctl::mid_at(kArrow) && !ctl::mid_at(kTerrain),
          "only that part's hooks go in");
    frame(g);
    CHECK(std::fabs(g_h->fog[0] - 1) < 1e-5f && std::fabs(g_h->fog[1] - 0.5f) < 1e-5f && g_h->fog[2] == 0 &&
              g_h->quad == 0xffffffff,
          "the colour is the mod's, the opacity stays the game's");
    KilnMapLook o{};
    o.size = sizeof o;
    o.flags = KILN_MAP_LOOK_FOG_OPACITY | KILN_MAP_LOOK_OWN_ARROW;
    o.fog_opacity = 0.5f;
    o.own_arrow = 0xff0000ff;
    CHECK(t->look_set(10, &o, &b) == KILN_OK, "another mod: the opacity and the own arrow");
    fake::tick();
    frame(g);
    CHECK(g_h->quad == 0x80ffffff && std::fabs(g_h->fog[0] - 1) < 1e-5f && g_h->arrow[0] == 0xff0000ff &&
              g_h->arrow[1] == 0xffffffff,
          "each part on its own: both mods' values show, the other players' arrows stay the game's");
    const KilnMapLookInfo now = look_info();
    CHECK(now.looks == 2 && now.showing[0] == 9 && now.showing[1] == 10 && now.showing[2] == 10 && now.showing[3] == 0 &&
              now.look.flags == (KILN_MAP_LOOK_FOG_COLOUR | KILN_MAP_LOOK_FOG_OPACITY | KILN_MAP_LOOK_OWN_ARROW) &&
              now.look.fog_opacity == 0.5f && now.look.fog_red == 1,
          "what shows, and whose it is");
    KilnResult rc;
    CHECK(look_info(b, &rc).owner == 10 && rc == KILN_OK && look_info(b).look.own_arrow == 0xff0000ff, "one look as it was set");
    map_owner_retired(10);
    frame(g);
    look_info(b, &rc);
    CHECK(g_h->quad == 0xffffffff && g_h->arrow[0] == 0xffffffff && rc == KILN_ERR_NOT_FOUND, "its mod ends: the game's again");
    CHECK(t->look_remove(a) == KILN_OK && t->look_remove(a) == KILN_ERR_NOT_FOUND, "taken away once");
    frame(g);
    CHECK(std::fabs(g_h->fog[0] - 0.16862f) < 1e-3f, "the game's colour again");
}

void look_off_with_reasons() {
    FakeGame g;
    reset(g, [] { fake::rows.erase("map.arrow_tint"); });
    KilnMapLook l{};
    l.size = sizeof l;
    l.flags = KILN_MAP_LOOK_OWN_ARROW;
    KilnHandle a = 0;
    CHECK(map_table()->look_set(9, &l, &a) == KILN_ERR_UNAVAILABLE, "no part works: unavailable");
    KilnMapLookInfo i = look_info();
    CHECK(!(i.available & KILN_MAP_LOOK_OWN_ARROW) && (i.available & KILN_MAP_LOOK_FOG_COLOUR) &&
              std::string(i.reason).find("map.arrow_tint did not resolve") != std::string::npos,
          "the others work, the reason names it (%s)", i.reason);
    l.flags |= KILN_MAP_LOOK_FOG_OPACITY | KILN_MAP_LOOK_FOG_COLOUR;
    l.fog_red = 1;
    CHECK(map_table()->look_set(9, &l, &a) == KILN_OK, "with a part that works it is taken");
    fake::refused_mid = kFogQuad;
    fake::tick();
    i = look_info();
    CHECK(!(i.available & (KILN_MAP_LOOK_FOG_COLOUR | KILN_MAP_LOOK_FOG_OPACITY)) && (i.available & KILN_MAP_LOOK_TERRAIN) &&
              std::string(i.reason).find("map.fog_look: hooking") != std::string::npos,
          "a refused hook: that part is off and says so (%s)", i.reason);
    frame(g);
    CHECK(std::fabs(g_h->fog[0] - 0.16862745f) < 1e-5f, "a partially installed fog group changes nothing");
}

void filters_and_players() {
    FakeGame g;
    reset(g);
    const KilnMapApi* t = map_table();
    uint32_t n = 99;
    CHECK(t->filters(nullptr, 0, &n) == KILN_ERR_NOT_FOUND && n == 0, "no UI frame yet: nothing to read");
    g_h->map = false;  // both work with the map closed
    frame(g);
    CHECK(t->filters(nullptr, 0, nullptr) == KILN_ERR_INVALID_ARGUMENT, "filters: a count is needed");
    g_h->play[kFilterCount] = 3;
    const KilnMapFilter rows[3] = {{kRed, 1, 1, 0xbeef}, {kBlue, 1, 0, 0}, {0x333, 2, 7, 0}};
    std::memcpy(g_h->play + kFilterList, rows, sizeof rows);
    KilnMapFilter out[KILN_MAP_FILTERS] = {};
    CHECK(t->filters(out, KILN_MAP_FILTERS, &n) == KILN_OK && n == 3 && out[0].type == kRed && out[0].on == 1 &&
              out[0].reserved == 0 && out[1].on == 0 && out[2].category == 2 && out[2].on == 1,
          "the filters as they stand");
    KilnMapFilter two[2] = {};
    CHECK(t->filters(two, 2, &n) == KILN_ERR_BUFFER_TOO_SMALL && n == 3 && two[1].type == kBlue, "a small buffer: what fits");
    g_h->play[kFilterCount] = KILN_MAP_FILTERS + 1;
    CHECK(t->filters(out, KILN_MAP_FILTERS, &n) == KILN_ERR_NOT_FOUND, "a count the list has no room for: not read");
    KilnMapPlayer p[KILN_MAP_PLAYERS] = {};
    CHECK(t->players(p, KILN_MAP_PLAYERS, &n) == KILN_OK && n == 3 && p[0].flags == KILN_MAP_PLAYER_OWN && p[0].x == 100 &&
              p[0].y == 20 && p[0].z == 300 && p[1].flags == 0 && p[2].flags == KILN_MAP_PLAYER_AT_MARKER &&
              p[2].offset_x == 6 && p[2].offset_y == -4,
          "the arrows the map draws: mine, another's, one beside a marker");
    players_rows = KILN_MAP_PLAYERS + 20;
    CHECK(t->players(p, KILN_MAP_PLAYERS, &n) == KILN_OK && n == KILN_MAP_PLAYERS, "more than there is room for: the rest is left out");
    ctl::this_thread = 78;
    CHECK(t->players(p, KILN_MAP_PLAYERS, &n) == KILN_ERR_WRONG_THREAD && t->filters(out, 1, &n) == KILN_ERR_WRONG_THREAD,
          "another thread: refused");
    ctl::this_thread = ctl::ui_thread;
    players_fault = true;
    CHECK(t->players(p, 1, &n) == KILN_ERR_UNAVAILABLE &&
              std::count(fake::rows_off.begin(), fake::rows_off.end(), "map.players") == 1,
          "the game's function faults: off and reported");
    players_fault = false;
    CHECK(t->players(p, 1, &n) == KILN_ERR_UNAVAILABLE, "and not called again");
}

// A layer that hides the terrain (with the layers' own fakes: they need the drawing UI context).
void no_terrain_under_a_layer() {
    FakeGame g;
    reset(g);
    lay::reset();
    measured();
    fill();
    KilnMapLayerDesc d{};
    d.size = sizeof d;
    d.display_name = KilnStr{"Dungeon", 7};
    lay::Seen s;
    KilnHandle h = 0;
    CHECK(map_table()->layer_create(9, &d, &lay::draw, &lay::release, &s, &h) == KILN_OK, "a layer");
    fake::tick();
    frame(g);
    CHECK(!ctl::mid_at(kTerrain) && g_h->terrain_rip == kTerrain, "a layer that keeps the terrain hooks nothing");
    d.flags = KILN_MAP_LAYER_HIDE_TERRAIN;
    CHECK(map_table()->layer_update(h, &d) == KILN_OK, "it hides the terrain now");
    fake::tick();
    frame(g);
    CHECK(ctl::mid_at(kTerrain) && g_h->terrain_rip == kTerrainSkip, "the terrain's draw is skipped as the game skips it");
    d.flags |= KILN_MAP_LAYER_HIDDEN;
    map_table()->layer_update(h, &d);
    frame(g);
    CHECK(g_h->terrain_rip == kTerrain, "the layer hidden: the terrain is back");
    d.flags = KILN_MAP_LAYER_HIDE_TERRAIN;
    map_table()->layer_update(h, &d);
    frame(g);
    CHECK(g_h->terrain_rip == kTerrainSkip, "shown again: skipped again");
    map_owner_retired(9);
    frame(g);
    CHECK(g_h->terrain_rip == kTerrain, "its mod ends: the terrain is back");
}

void run() {
    auto game = std::make_unique<Game>();
    g_h = game.get();
    install();
    nothing_without_a_user();
    hold_the_map();
    hold_and_menus();
    late_release();
    holds_end();
    point_at_a_marker();
    select_a_marker();
    select_a_place();
    replaced_selection();
    read_the_card();
    hold_faults();
    off_with_reasons();
    looks_of_the_map();
    look_off_with_reasons();
    filters_and_players();
    no_terrain_under_a_layer();
    uninstall();
    ctl::reset();
    g_h = nullptr;
}
}  // namespace hld
