// SPDX-License-Identifier: MIT
// preset_tiles.h on a made-up page of the game: the same arrays, offsets and order of steps as the game's own code
// (docs/re/character-editor-creator.md). What it proves above all: no number of a mod's preset ever stands in the page's
// memory or in a byte that leaves it, whatever the player, the mods and Kiln do, and in whatever order.
#include "../preset_tiles.h"

#include <cstdio>
#include <cstdlib>
#include <random>
#include <set>

using namespace kiln::chareditor;

#define CHECK(x)                                                                    \
    do {                                                                            \
        if (!(x)) {                                                                 \
            std::fprintf(stderr, "%s:%d: CHECK(%s)\n", __FILE__, __LINE__, #x);     \
            std::exit(1);                                                           \
        }                                                                           \
    } while (0)

namespace {

constexpr size_t kTab = 0xe50, kTabs = 10, kPresets = 25, kHairs = 12;
constexpr uint32_t kStale = 0xDEADBEEFu;  // what lies in a record nobody filled this frame

uint32_t preset_id(size_t i) { return 0x10000000u + static_cast<uint32_t>(i) * 0x01010101u; }
uint32_t hair_id(size_t i) { return 0x40000000u + static_cast<uint32_t>(i) * 0x00110011u; }
bool is_preset(uint32_t id) {
    for (size_t i = 0; i < kPresets; ++i)
        if (preset_id(i) == id) return true;
    return false;
}

bool mem_read(void* dst, uintptr_t src, size_t n) { return src ? (std::memcpy(dst, reinterpret_cast<const void*>(src), n), true) : false; }
bool mem_write(uintptr_t dst, const void* src, size_t n) { return dst ? (std::memcpy(reinterpret_cast<void*>(dst), src, n), true) : false; }

PresetLayout layout() {
    PresetLayout l;
    l.tab_stride = kTab;
    l.page_tab = 0xc0;
    l.page_resync = 0xb9;
    return l;
}
const PresetLayout kLayout = layout();

// The game's page. A tab is {type, group, .., options at +0x20 {data, count, cap}, 64 inline records at +0x48}.
struct Game {
    alignas(16) uint8_t tabs[kTab * kTabs]{};
    alignas(16) uint8_t state[0x150]{};
    alignas(16) uint8_t draft[88]{};  // A, then B
    uint64_t selected[kTabs]{};
    uint64_t remembered = 0;          // the grid's own index, one for all tabs
    std::vector<uint32_t> applied;    // every id ApplyPresetSelect got
    std::vector<uint8_t> sent;        // the last 0x43
    int scrolls = 0;

    Game() {
        put(state, uint64_t{reinterpret_cast<uintptr_t>(selected)});
        put(state + 8, uint64_t{kTabs});
        put(state + 16, uint64_t{kTabs});
        put(draft + 8, preset_id(3));
        put(draft + 44 + 8, preset_id(3));
        put(draft + 44 + 12, hair_id(2));
        std::memset(tabs, 0xEF, sizeof(tabs));
        reset_selections_next = true;
    }
    bool reset_selections_next;

    template <class T> static void put(uint8_t* at, T v) { std::memcpy(at, &v, sizeof(v)); }
    template <class T> static T get(const uint8_t* at) { T v; std::memcpy(&v, at, sizeof(v)); return v; }
    uint8_t* tab(size_t i) { return tabs + i * kTab; }
    uint8_t* option(size_t t, uint64_t i) { return tab(t) + 0x48 + i * 0x38; }
    uint64_t count(size_t t) { return get<uint64_t>(tab(t) + 0x28); }
    uint32_t preset() { return get<uint32_t>(draft + 8); }
    uint32_t shown_preset() { return get<uint32_t>(draft + 44 + 8); }
    uint32_t hair() { return get<uint32_t>(draft + 44 + 12); }
    uint64_t open_tab() { return get<uint64_t>(state + 0xc0); }

    void fill(size_t t, uint8_t type, uint8_t group, size_t n, uint32_t (*id)(size_t)) {
        for (size_t i = 0; i < 64; ++i)  // nothing in a record nobody fills may be taken for an option
            for (size_t w = 0; w < 0x38; w += 4) put(option(t, i) + w, kStale);
        put(tab(t), type);
        put(tab(t) + 1, group);
        put(tab(t) + 0x20, uint64_t{reinterpret_cast<uintptr_t>(option(t, 0))});
        put(tab(t) + 0x28, uint64_t{n});
        put(tab(t) + 0x30, uint64_t{64});
        for (size_t i = 0; i < n; ++i) {
            std::memset(option(t, i), 0, 0x38);
            put(option(t, i) + 0x18, id(i));
            put(option(t, i) + 0x1c, 0x70000000u + static_cast<uint32_t>(t * 100 + i));
            option(t, i)[0x2c] = 1;
        }
    }
    void build_tabs() {
        fill(0, 0, 0, kPresets, &preset_id);
        for (size_t t = 1; t < kTabs; ++t) fill(t, static_cast<uint8_t>(t == 1 ? 2 : t + 1), t == 9 ? 2 : 1, kHairs, &hair_id);
    }
    void reset_selections() {
        for (uint64_t& s : selected) s = 0;
        for (uint64_t i = 0; i < count(0); ++i)
            if (get<uint32_t>(option(0, i) + 0x18) == shown_preset()) { selected[0] = i; break; }
        select_hair();
        state[0xb9] = 1;
    }
    void select_hair() {
        for (uint64_t i = 0; i < count(1); ++i)
            if (get<uint32_t>(option(1, i) + 0x18) == hair()) { selected[1] = i; break; }
    }
    // The grid of the open tab; click = the tile pressed, or -1.
    bool grid(int64_t click) {
        const uint64_t t = open_tab();
        if (state[0xb9]) {
            remembered = selected[t];
            state[0xb9] = 0;
            ++scrolls;
        }
        if (click >= 0 && static_cast<uint64_t>(click) < count(t)) remembered = static_cast<uint64_t>(click);
        if (remembered == selected[t] || selected[t] >= count(t)) return false;
        selected[t] = remembered;
        return true;
    }
    void commit() {
        const uint32_t old = preset();
        const uint32_t id = get<uint32_t>(option(0, selected[0]) + 0x18);  // no look at the count, as in the game
        if (id != old) {
            put(state + 0xc8, old);
            put(draft + 8, id);
            applied.push_back(id);
            CHECK(is_preset(id));
            put(draft + 44 + 12, hair_id(id % kHairs));  // the preset's own hair
            select_hair();
        }
        if (selected[1] < count(1)) put(draft + 44 + 12, get<uint32_t>(option(1, selected[1]) + 0x18));
    }
    void push() {
        sent.assign(draft, draft + sizeof(draft));
    }
};

// Kiln's side, in the order of character_editor.cpp's hooks.
struct Kiln {
    PresetTiles tiles;
    PresetPage page{Mem{&mem_read, &mem_write}, kLayout};
    PresetPick last;
    uint64_t pick = 0;

    void frame(Game& g, int64_t click = -1, bool reset = false, bool hooked = true) {
        const auto state = reinterpret_cast<uintptr_t>(g.state), draft = reinterpret_cast<uintptr_t>(g.draft);
        last = {};
        const bool on = hooked && tiles.any();
        if (hooked) page.begin();
        g.build_tabs();
        if (on) page.append(reinterpret_cast<uintptr_t>(g.tabs), kTabs, tiles.list());
        check(g);
        if (reset || g.reset_selections_next) g.reset_selections();
        g.reset_selections_next = false;
        if (on) page.before_grid(state, draft, tiles.marked());
        uint64_t before = 0;
        const bool ours = on && g.open_tab() == 0 && page.index(before);
        bool changed = g.grid(click);
        if (ours) {
            last = page.after_grid(draft, before);
            if (last.refused) changed = false;
            if (last.any) pick = tiles.picked(last.key);
        }
        check(g);
        if (changed) g.commit();
        Game::put(g.draft + 44 + 8, g.preset());
        if (hooked) page.after_page(draft);
        g.push();
        check(g);
        CHECK(!hooked || g.selected[0] < kPresets);  // nothing of Kiln's index is left between two frames
    }

    // THE RULE, over all the memory of the page and all that is sent.
    void check(Game& g) {
        for (const uint8_t* id : {g.draft + 8, g.draft + 44 + 8}) CHECK(is_preset(Game::get<uint32_t>(id)));
        for (uint64_t i = 0; i < g.count(0); ++i) CHECK(is_preset(Game::get<uint32_t>(g.option(0, i) + 0x18)));
        CHECK(g.count(0) <= 64);
        std::set<uint32_t> foreign;
        for (const auto& t : tiles.list()) foreign.insert({static_cast<uint32_t>(t.key), static_cast<uint32_t>(t.key >> 32), static_cast<uint32_t>(t.image_key)});
        const auto clean = [&](const uint8_t* p, size_t n) {
            for (size_t i = 0; i + 4 <= n; ++i) CHECK(!foreign.count(Game::get<uint32_t>(p + i)));
        };
        if (foreign.empty()) return;
        for (uint64_t i = 0; i < g.count(0); ++i) clean(g.option(0, i), 0x38);
        clean(g.state, sizeof(g.state));
        clean(g.draft, sizeof(g.draft));
        clean(g.sent.data(), g.sent.size());
    }
};

KilnCharEditorPresetTile tile(uint32_t n, uint32_t base, uint32_t flags = 0) {
    KilnCharEditorPresetTile t{};
    t.size = sizeof(t);
    t.base_preset = base;
    t.key = 0xF1F2F30000000000ull + 0x100000000ull * n + 0xE5E60000u + n;
    t.flags = flags;
    t.image_key = 0xC7C80000u + n;
    t.name = KilnStr{"Face", 4};
    return t;
}

void picks() {
    Game g;
    Kiln k;
    const KilnCharEditorPresetTile list[] = {tile(1, preset_id(5)), tile(2, preset_id(5)), tile(3, preset_id(3)),
                                             tile(4, preset_id(7), KILN_CHAR_EDITOR_TILE_LOCKED)};
    CHECK(k.tiles.set(7, list, 4) == KILN_OK);
    k.frame(g);
    CHECK(g.count(0) == kPresets + 4 && g.selected[0] == 3 && g.applied.empty());

    // A mod's tile: the game applies its base, by itself.
    k.frame(g, kPresets);
    CHECK(k.last.any && k.last.key == list[0].key && k.tiles.has_more());
    CHECK((g.applied == std::vector<uint32_t>{preset_id(5)}) && g.preset() == preset_id(5) && g.selected[0] == 5);
    CHECK(g.hair() == hair_id(preset_id(5) % kHairs));
    k.frame(g);  // it stays marked, and nothing is picked again
    CHECK(!k.last.any && g.applied.size() == 1 && g.remembered == kPresets && k.page.tile(g.remembered)->key == list[0].key);
    const int scrolls = g.scrolls;
    for (int i = 0; i < 5; ++i) k.frame(g);
    CHECK(g.scrolls == scrolls && !k.last.any);  // and the list doesn't jump back to it each frame
    k.frame(g, kPresets);                        // the same one again: nothing, as for the game's
    CHECK(!k.last.any && g.applied.size() == 1);

    // Another one of the same base, then the base itself: the game applies the base each time.
    k.frame(g, kPresets + 1);
    CHECK(k.last.any && k.last.key == list[1].key && g.applied.size() == 2 && g.applied.back() == preset_id(5));
    k.frame(g, 5);
    CHECK(k.last.any && k.last.key == 0 && g.applied.size() == 3 && g.applied.back() == preset_id(5) && !k.tiles.has_more());
    k.frame(g);
    CHECK(!k.last.any && g.selected[0] == 5 && g.remembered == 5);

    // A locked one: nothing changes.
    k.frame(g, kPresets + 3);
    CHECK(k.last.refused && !k.last.any && g.applied.size() == 3 && g.preset() == preset_id(5));
    k.frame(g);
    CHECK(g.remembered == 5 && !k.last.any && !k.last.refused);

    // One of the game's after another of the game's: the character may wear a mod's preset that has no tile.
    k.frame(g, 9);
    CHECK(k.last.any && k.last.key == 0 && !k.tiles.has_more() && g.applied.back() == preset_id(9));

    // Other tabs: a hair or colour changes nothing about the marked tile.
    k.frame(g, kPresets + 2);
    CHECK(g.preset() == preset_id(3));
    Game::put(g.state + 0xc0, uint64_t{1});
    g.state[0xb9] = 1;
    k.frame(g);
    const size_t applied = g.applied.size();
    k.frame(g, 6);
    CHECK(g.hair() == hair_id(6) && g.applied.size() == applied && k.tiles.marked() == list[2].key);
    Game::put(g.state + 0xc0, uint64_t{0});
    g.state[0xb9] = 1;
    k.frame(g);
    CHECK(g.remembered == kPresets + 2 && g.hair() == hair_id(6));

    // Reset: the page marks the opened setup's own preset; Kiln marks what the character has.
    k.pick = k.tiles.picked(0);
    Game::put(g.draft + 8, preset_id(3));
    Game::put(g.draft + 44 + 8, preset_id(3));
    k.frame(g, -1, true);
    CHECK(g.remembered == 3 && g.selected[0] == 3);
    CHECK(k.tiles.mark(list[2].key, k.pick, 0) == KILN_OK);
    k.frame(g);
    CHECK(g.remembered == kPresets + 2 && !k.last.any);
    CHECK(k.tiles.mark(list[0].key, k.pick - 1, 0) == KILN_ERR_NOT_FOUND);  // an answer to an older pick
    CHECK(k.tiles.marked() == list[2].key);
}

void lists() {
    // Nobody asks: not one byte of the page is touched.
    Game a, b;
    Kiln k, none;
    a.reset_selections_next = b.reset_selections_next = false;
    k.frame(a);
    b.build_tabs();
    CHECK(std::memcmp(a.tabs + 0x48, b.tabs + 0x48, 64 * 0x38) == 0 && a.count(0) == kPresets);
    CHECK(std::memcmp(a.state + 16, b.state + 16, sizeof(a.state) - 16) == 0);

    // More than fit: the first ones.
    Game g;
    std::vector<KilnCharEditorPresetTile> many;
    for (uint32_t i = 0; i < 50; ++i) many.push_back(tile(i, preset_id(i % kPresets)));
    CHECK(k.tiles.set(7, many.data(), 50) == KILN_OK);
    k.frame(g);
    CHECK(g.count(0) == 64 && k.page.tile(63)->key == many[38].key && !k.page.tile(64) && !k.page.tile(24));
    k.frame(g, 63);
    CHECK(k.last.key == many[38].key);

    // A base the creator doesn't list needs the caller's word for it; the others keep their places.
    const KilnCharEditorPresetTile odd[] = {tile(1, 0x12345678u), tile(2, preset_id(4))};
    CHECK(k.tiles.set(7, odd, 2) == KILN_OK);
    Game h;
    k.frame(h);
    CHECK(h.count(0) == kPresets + 1 && k.page.tile(kPresets)->key == odd[1].key);

    // Bad calls change nothing.
    auto bad = tile(1, preset_id(1));
    bad.key = 0;
    CHECK(k.tiles.set(7, &bad, 1) == KILN_ERR_INVALID_ARGUMENT && k.tiles.set(0, odd, 2) == KILN_ERR_INVALID_ARGUMENT);
    bad = tile(1, 0);
    CHECK(k.tiles.set(7, &bad, 1) == KILN_ERR_INVALID_ARGUMENT && k.tiles.set(7, nullptr, 1) == KILN_ERR_INVALID_ARGUMENT);
    CHECK(k.tiles.list().size() == 2);
    const KilnOwner other = 8, own = 7;
    k.tiles.clear(&other);
    CHECK(k.tiles.any());
    k.tiles.clear(&own);
    CHECK(!k.tiles.any() && k.tiles.set(7, nullptr, 0) == KILN_OK);
}

// The mod goes while its tile is chosen, comes back, and Kiln's hooks stop from one frame to the next.
void going() {
    Game g;
    Kiln k;
    const KilnCharEditorPresetTile list[] = {tile(1, preset_id(5)), tile(2, preset_id(6))};
    k.tiles.set(7, list, 2);
    k.frame(g);
    k.frame(g, kPresets + 1);
    k.frame(g);
    k.tiles.set(7, list, 1);
    for (int i = 0; i < 3; ++i) {
        k.frame(g);
        CHECK(g.remembered == 6 && g.selected[0] == 6 && g.preset() == preset_id(6) && !k.last.any);
    }
    k.tiles.set(7, nullptr, 0);
    k.frame(g);
    CHECK(g.remembered == 6 && g.count(0) == kPresets);
    k.tiles.set(7, list, 2);
    k.frame(g);
    CHECK(g.remembered == kPresets + 1);  // back with the mod: the mark was never taken away
    k.frame(g, -1, false, false);          // Kiln gone: the game stands on the base's own tile and reads nothing past its list
    CHECK(g.remembered == 6 && g.selected[0] == 6 && g.preset() == preset_id(6));
    k.frame(g, 2, false, false);
    CHECK(g.preset() == preset_id(2));

    // An index past this frame's list, whoever left it: taken back before the game reads a record there.
    k.tiles.mark(0, k.pick, 0);
    g.selected[0] = g.remembered = 60;
    k.frame(g);
    CHECK(g.remembered == 2 && g.selected[0] == 2 && g.preset() == preset_id(2) && !k.last.any);
}

// Every number out of the game's lists is held against the room there is before Kiln writes by it.
void room() {
    const auto page = [](Game& g, uint64_t count, uint64_t cap, uint64_t tabs = kTabs) {
        g.build_tabs();
        Game::put(g.tab(0) + 0x28, count);
        Game::put(g.tab(0) + 0x30, cap);
        PresetPage p{Mem{&mem_read, &mem_write}, kLayout};
        p.begin();
        std::vector<PresetTile> tiles;
        for (uint32_t i = 0; i < 50; ++i) tiles.push_back({0xF1F2F30000000000ull + i, preset_id(3), i ? 0u : uint32_t{KILN_CHAR_EDITOR_TILE_LOCKED}, 0, "Face"});
        p.append(reinterpret_cast<uintptr_t>(g.tabs), tabs, tiles);
        return p;
    };
    // Room for five more: five. No room, more than there is room for, more than a tab holds, none, or no tab: not one byte.
    Game five;
    CHECK(page(five, kPresets, kPresets + 5).count() == kPresets + 5 && five.count(0) == kPresets + 5);
    CHECK(Game::get<uint32_t>(five.option(0, kPresets + 5) + 0x18) == kStale);
    const uint64_t odd[][3] = {{kPresets, kPresets, kTabs}, {kPresets, 3, kTabs}, {65, 200, kTabs}, {uint64_t{1} << 60, 64, kTabs}, {0, 64, kTabs}, {kPresets, 64, 0}};
    for (const auto& o : odd) {
        Game g, same;
        page(g, o[0], o[1], o[2]);
        same.build_tabs();
        CHECK(g.count(0) == o[0] && std::memcmp(g.option(0, 0), same.option(0, 0), 64 * 0x38) == 0);
    }
    // The page's list of picks is shorter than the tab's place in it: no index is read or written.
    Game brief;
    auto p = page(brief, kPresets, 64);
    Game::put(brief.state + 8, uint64_t{0});
    brief.selected[0] = 60;
    p.before_grid(reinterpret_cast<uintptr_t>(brief.state), reinterpret_cast<uintptr_t>(brief.draft), 0);
    p.after_page(reinterpret_cast<uintptr_t>(brief.draft));
    CHECK(brief.selected[0] == 60 && brief.state[0xb9] == 0);
    // The count alone cannot promise space for a pick.
    Game short_picks;
    auto short_page = page(short_picks, kPresets, 64);
    Game::put(short_picks.state + 16, uint64_t{0});
    short_picks.selected[0] = 60;
    short_page.before_grid(reinterpret_cast<uintptr_t>(short_picks.state), reinterpret_cast<uintptr_t>(short_picks.draft), 0);
    CHECK(short_picks.selected[0] == 60 && short_picks.state[0xb9] == 0);
    // A smaller game list doesn't expand the mod budget.
    Game fewer;
    CHECK(page(fewer, 20, 64).count() == 20 + 39);
    PresetTiles list;
    std::vector<KilnCharEditorPresetTile> many;
    for (uint32_t i = 0; i < 50; ++i) many.push_back(tile(i, preset_id(i % kPresets)));
    CHECK(list.set(7, many.data(), 50) == KILN_OK && list.list().size() == 39);
    // A locked tile picked from an index that is no record's: back to the draft's own, not to that one.
    Game g;
    auto q = page(g, kPresets, 64);
    g.selected[0] = 3;
    q.before_grid(reinterpret_cast<uintptr_t>(g.state), reinterpret_cast<uintptr_t>(g.draft), 0);
    for (const uint64_t now : {uint64_t{kPresets}, uint64_t{64}, ~uint64_t{0}}) {
        g.selected[0] = now;
        CHECK(q.after_grid(reinterpret_cast<uintptr_t>(g.draft), 1000).refused && g.selected[0] == 3);
    }
}

// Everything at once, in any order.
void anything(uint32_t seed) {
    std::mt19937 rng(seed);
    const auto roll = [&](uint32_t n) { return static_cast<uint32_t>(rng() % n); };
    Game g;
    Kiln k;
    std::vector<KilnCharEditorPresetTile> list;
    for (int step = 0; step < 4000; ++step) {
        int64_t click = -1;
        bool reset = false, hooked = true;
        switch (roll(12)) {
            case 0: case 1: case 2: case 3: click = roll(70); break;
            case 4:
                Game::put(g.state + 0xc0, uint64_t{roll(3) ? 0u : 1u});
                g.state[0xb9] = 1;
                break;
            case 5: {
                list.clear();
                const uint32_t n = roll(60);
                for (uint32_t i = 0; i < n; ++i) {
                    const uint32_t base = roll(kPresets);
                    list.push_back(tile(roll(200), preset_id(base), roll(3)));
                }
                k.tiles.set(7, list.data(), n);
                break;
            }
            case 6: k.tiles.mark(list.empty() ? 5 : list[roll(static_cast<uint32_t>(list.size()))].key, k.pick - roll(2), roll(2)); break;
            case 7:
                k.pick = k.tiles.picked(0);
                Game::put(g.draft + 8, preset_id(3));
                Game::put(g.draft + 44 + 8, preset_id(3));
                reset = true;
                break;
            case 8: hooked = false; break;
            case 9: {  // a mod's SetDraft: another preset of the game's
                const uint32_t id = preset_id(roll(kPresets));
                Game::put(g.draft + 8, id);
                Game::put(g.draft + 44 + 8, id);
                break;
            }
            default: break;
        }
        const size_t applied = g.applied.size();
        k.frame(g, click, reset, hooked);
        if (k.last.any && k.last.key) {
            CHECK(g.applied.size() == applied + 1);
            bool base = false;
            for (const auto& t : list) base = base || (t.key == k.last.key && t.base_preset == g.applied.back());
            CHECK(base && g.preset() == g.applied.back());
        }
        if (k.last.refused) CHECK(g.applied.size() == applied);
    }
}

}  // namespace

int main() {
    picks();
    lists();
    going();
    room();
    for (uint32_t s = 1; s <= 40; ++s) anything(s);
    std::printf("preset_tiles ok\n");
}
