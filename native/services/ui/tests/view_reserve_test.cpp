// SPDX-License-Identifier: MIT
// Room for a second view of the world (view_reserve.h) and the one count of the renderer's scenes (scene_ledger.h), over a
// small stand-in of the game's start: a task system, a fog pool, a renderer and views laid out as the game lays them out.
// First of all the start nobody asked anything of: no link, no read, no write, no line, no allocation, the same bytes.
#include <cassert>
#include <cstdio>
#include <cstdlib>
#include <new>
#include <set>
#include <stdexcept>
#include <string>
#include <vector>

#include "../character_preview_backend.h"
#include "../second_view_setting.h"
#include "../view_reserve.h"

static unsigned allocations{};
void* operator new(std::size_t bytes) {
    if (void* p = std::malloc(bytes ? bytes : 1)) { ++allocations; return p; }
    throw std::bad_alloc{};
}
void operator delete(void* p) noexcept { std::free(p); }
void operator delete(void* p, std::size_t) noexcept { std::free(p); }

#define CHECK(c) do { if (!(c)) { std::printf("FAIL %s:%d: %s\n", __FILE__, __LINE__, #c); std::exit(1); } } while (0)

namespace {
using namespace kui::wview;

template <size_t N> struct Block {
    alignas(16) uint8_t data[N]{};
    template <class T> void put(size_t at, T v) { std::memcpy(data + at, &v, sizeof v); }
    template <class T> T get(size_t at) const { T v; std::memcpy(&v, data + at, sizeof v); return v; }
    bool operator==(const Block& o) const { return !std::memcmp(data, o.data, N); }
};

// kiln-game-value: not a game value: a stand-in's own layout, the shape sigdb render-view.json records for client 27410447
Layout layout() {
    Layout l;
    l.task_count = 0x20, l.root_tasks = 0x148, l.queues_made = 0xf0, l.queues_used = 0xe0;
    l.fog_asked = 0x20, l.fog_made = 0x18;
    l.root_scenes = 0x200, l.scenes_made = 0x40, l.scenes_live = 0x58, l.root_limit = 0x300, l.root_counted = 0x304;
    l.view_parts = 4, l.view_scene = 0xa0, l.scene_root = 0x18;
    return l;
}

struct Machine final : Host {
    unsigned links = 0, reads = 0, writes = 0, lines = 0, preflights = 0, asked_device = 0;
    std::set<unsigned> in;
    bool found = true, hangs = false, readable = true;
    int refuse = -1;
    uintptr_t checked = 0;
    std::string last;
    bool read(void* out, uintptr_t at, size_t n) override {
        ++reads;
        return readable && at > 4096 && (std::memcpy(out, reinterpret_cast<const void*>(at), n), true);
    }
    bool write(uintptr_t at, const void* from, size_t n) override {
        ++writes;
        return at > 4096 && (std::memcpy(reinterpret_cast<void*>(at), from, n), true);
    }
    bool preflight(Layout& out, const char** why) override {
        ++preflights;
        out = layout();
        if (!found) *why = "render/FogTilesCreate was not found";
        return found;
    }
    bool attach(Link l) override {
        if (int(l) == refuse) return false;
        ++links;
        return in.insert(unsigned(l)).second;
    }
    void detach(Link l) override { --links; in.erase(unsigned(l)); }
    bool device_conflict(uintptr_t scene, const char** why) override {
        checked = scene;
        ++asked_device;
        if (hangs && scene) *why = "this card hung";
        return hangs && scene;
    }
    void log(int, const char* line) override { ++lines; last = line; }
};

// The game's start as far as it matters here. Each constructor keeps what its description said while it ran.
struct Game {
    Block<0x60> tasks_asked, fog_asked, config;
    Block<0x100> tasks;
    Block<0x40> fog;
    Block<0x400> root;
    Block<0x200> view, scene, preview, preview_scene;
    Block<kCreateBytes> players, inventory;
    Block<kBindBytes> join, nothing;
    Block<16> result;
    uint32_t base_queues = 32;

    Game() {
        for (size_t i = 0; i != sizeof tasks_asked.data; ++i) tasks_asked.data[i] = fog_asked.data[i] = uint8_t(i * 7 + 3);
        tasks_asked.put<uint32_t>(0x20, 32);
        fog_asked.put<uint32_t>(0x20, 24), fog_asked.put<uint32_t>(0x24, 24), fog_asked.put<uint32_t>(0x28, 16);
        config.put<uint32_t>(0x50, 2), config.put<uint32_t>(0x54, 64);
        for (size_t i = 0; i != kCreateBytes; ++i) players.data[i] = inventory.data[i] = uint8_t(i);
        players.put<uint32_t>(4, kPlayersView), inventory.put<uint32_t>(4, 8);
        for (size_t i = 0; i != kBindBytes; ++i) join.data[i] = uint8_t(200 - i);
    }
    static void* make_tasks(void* self, void* description) {
        auto& g = *static_cast<Game*>(self);
        g.tasks.put(0xf0, static_cast<Block<0x60>*>(description)->get<uint32_t>(0x20));
        g.tasks.put<uint32_t>(0xe0, 0);
        return &g.tasks;
    }
    static void make_fog(void* pool, const void* description) {
        std::memcpy(static_cast<uint8_t*>(pool) + 0x18, static_cast<const uint8_t*>(description) + 0x20, 12);
    }
    void make_renderer() {
        const auto scenes = config.get<uint32_t>(0x50), limit = config.get<uint32_t>(0x54);
        root.put(0x148, reinterpret_cast<uintptr_t>(&tasks));
        root.put(0x240, scenes);
        root.put(0x300, std::min(scenes, limit));
        root.put<uint32_t>(0x304, 0);
    }
    static Game* now;
    static void* make_view(void* result, void* root, void* description) {
        Game& g = *now;
        const bool world = static_cast<Block<kCreateBytes>*>(description)->get<uint32_t>(4) == kPlayersView;
        auto& v = world ? g.view : g.preview;
        auto& s = world ? g.scene : g.preview_scene;
        v.put(0xa0, reinterpret_cast<uintptr_t>(&s));
        s.put(0, reinterpret_cast<uintptr_t>(&v));
        s.put(0x18, reinterpret_cast<uintptr_t>(root));
        static_cast<Block<16>*>(result)->put<uint8_t>(0, 0);
        static_cast<Block<16>*>(result)->put(8, reinterpret_cast<uintptr_t>(&v));
        g.tasks.put(0xe0, g.tasks.get<uint32_t>(0xe0) + 4);
        return result;
    }
    static void bind(void*, const void*) {}
    static void destroy(void** view) { *view = nullptr; }
};
Game* Game::now{};

struct Start {
    Game game;
    Machine host;
    Ledger ledger;
    Reserve reserve{host, ledger};
    explicit Start(uint32_t views = 1, bool allowed = true, bool run = true) {
        Game::now = &game;
        reserve.start(views, allowed);
        if (run) boot();
    }
    void boot() {
        reserve.task_system(&game, &game.tasks_asked, &Game::make_tasks);
        const auto plan = kpreview::plan_scene_pool_promotion(game.config.get<uint32_t>(0x50), game.config.get<uint32_t>(0x54));
        if (plan.changed) game.config.put(0x50, plan.target);
        reserve.renderer(reinterpret_cast<uintptr_t>(&game.config), 0x50, 0x54, plan.target, plan.extra_slots);
        game.make_renderer();
        reserve.fog_tiles(&game.fog, &game.fog_asked, &Game::make_fog);
    }
    void world(bool joined = true) {
        reserve.view_create(&game.result, &game.root, &game.players, &Game::make_view);
        if (joined) reserve.scene_bind(&game.scene, &game.join, &Game::bind);
    }
    KilnRenderViews read() {
        KilnRenderViews v{};
        v.size = sizeof v;
        reserve.read(v);
        return v;
    }
};

// ---- the start nobody asked anything of ----
void no_consumer() {
    static const Game before;
    Game game;
    Machine host;
    Ledger ledger;
    Reserve reserve(host, ledger);
    const auto allocated = allocations;
    reserve.start(0, true);
    CHECK(!reserve.armed() && !host.preflights && !host.links && host.in.empty());
    // the constructors, as the game calls them: nothing of Kiln is in their way, and were it, it would change nothing
    Game::now = &game;
    reserve.task_system(&game, &game.tasks_asked, &Game::make_tasks);
    reserve.fog_tiles(&game.fog, &game.fog_asked, &Game::make_fog);
    reserve.renderer(reinterpret_cast<uintptr_t>(&game.config), 0x50, 0x54, 2, 0);
    game.make_renderer();
    reserve.view_create(&game.result, &game.root, &game.players, &Game::make_view);
    reserve.scene_bind(&game.scene, &game.join, &Game::bind);
    CHECK(game.tasks_asked == before.tasks_asked && game.fog_asked == before.fog_asked && game.config == before.config);
    CHECK(game.players == before.players && game.join == before.join);
    CHECK(game.tasks.get<uint32_t>(0xf0) == 32 && game.fog.get<uint32_t>(0x18) == 24 && game.root.get<uint32_t>(0x240) == 2);
    KilnRenderViews v{};
    v.size = sizeof v;
    reserve.read(v);
    CHECK(v.state == KILN_RENDER_VIEWS_NONE && !v.reason && !v.requested && !v.next_start && !v.room && !v.detail[0]);
    World w;
    CHECK(!reserve.world(&w) && !reserve.open().ticket && !ledger.view());
    CHECK(!host.reads && !host.writes && !host.lines && !host.asked_device && allocations == allocated);
    // a request that comes now is too late for this start, and says so
    reserve.asked_later(1);
    reserve.read(v);
    CHECK(v.state == KILN_RENDER_VIEWS_NONE && v.reason == KILN_RENDER_VIEWS_NEEDS_RESTART && v.next_start == 1 && !v.requested && v.detail[0]);
    CHECK(reserve.open().reason == KILN_RENDER_VIEWS_NEEDS_RESTART && !host.links && !host.writes);
    std::puts("view reserve: no request: no links, reads, writes, lines or allocations, the same bytes");
}

// ---- one asked for ----
void raised() {
    static const Game before;
    Start s;
    CHECK(s.host.links == unsigned(Link::count) && s.host.preflights == 1);
    CHECK(s.game.tasks.get<uint32_t>(0xf0) == 48);
    CHECK(s.game.fog.get<uint32_t>(0x18) == 32 && s.game.fog.get<uint32_t>(0x1c) == 32 && s.game.fog.get<uint32_t>(0x20) == 16);
    CHECK(s.game.tasks_asked == before.tasks_asked && s.game.fog_asked == before.fog_asked);  // the caller has its own back
    CHECK(s.game.root.get<uint32_t>(0x240) == 32 && s.game.root.get<uint32_t>(0x300) == 32);
    CHECK(s.read().state == KILN_RENDER_VIEWS_WAITING && s.read().reason == KILN_RENDER_VIEWS_NO_WORLD);
    s.world(false);
    CHECK(s.read().state == KILN_RENDER_VIEWS_WAITING && !s.reserve.open().ticket);
    s.reserve.scene_bind(&s.game.preview_scene, &s.game.join, &Game::bind);  // another scene joins: not the player's
    World w;
    CHECK(!s.reserve.world(&w));
    const auto lines = s.host.lines;
    s.reserve.scene_bind(&s.game.scene, &s.game.join, &Game::bind);
    CHECK(s.host.lines == lines + 1 && s.host.last.find("48 task queue(s) (4 in use), 32 scene(s)") != std::string::npos);
    CHECK(s.reserve.world(&w) && w.bound && w.root == reinterpret_cast<uintptr_t>(&s.game.root) &&
          w.view == reinterpret_cast<uintptr_t>(&s.game.view) && w.scene == reinterpret_cast<uintptr_t>(&s.game.scene));
    CHECK(!std::memcmp(w.create.data(), s.game.players.data, kCreateBytes) && !std::memcmp(w.bind.data(), s.game.join.data, kBindBytes));
    const auto v = s.read();
    CHECK(v.state == KILN_RENDER_VIEWS_READY && v.room == 1 && v.requested == 1 && v.next_start == 1 && v.queues == 48 &&
          v.queues_used == 4 && v.scenes == 32 && v.drawn_limit == 32 && v.fog && !v.views && !v.detail[0]);
    // the game's inventory character is a view too, and none of this one's business
    const auto epoch = s.reserve.epoch();
    s.reserve.view_create(&s.game.result, &s.game.root, &s.game.inventory, &Game::make_view);
    CHECK(s.reserve.epoch() == epoch && s.reserve.world(&w) && w.view == reinterpret_cast<uintptr_t>(&s.game.view));
}

// The description is the caller's again also when the game's constructor throws through Kiln's link.
void unwinds() {
    static const Game before;
    Start s(1, true, false);
    uint32_t inside = 0;
    const auto thrower = [&](void*, void* d) -> void* {
        inside = static_cast<Block<0x60>*>(d)->get<uint32_t>(0x20);
        throw std::runtime_error("the game's own");
    };
    bool caught = false;
    try { s.reserve.task_system(&s.game, &s.game.tasks_asked, thrower); } catch (const std::runtime_error&) { caught = true; }
    CHECK(caught && inside == 48 && s.game.tasks_asked == before.tasks_asked);
    caught = false;
    try {
        s.reserve.fog_tiles(&s.game.fog, &s.game.fog_asked, [&](void*, const void* d) {
            inside = static_cast<const Block<0x60>*>(d)->get<uint32_t>(0x24);
            throw std::runtime_error("the game's own");
        });
    } catch (const std::runtime_error&) { caught = true; }
    CHECK(caught && inside == 32 && s.game.fog_asked == before.fog_asked);
}

void other_numbers() {
    struct { uint32_t asked, made; } queues[] = {{0, 0}, {15, 15}, {16, 48}, {32, 48}, {47, 48}, {48, 48}, {64, 64}, {4096, 4096}};
    for (const auto& q : queues) {
        Start s(1, true, false);
        s.game.tasks_asked.put(0x20, q.asked);
        const auto was = s.game.tasks_asked;
        for (int again = 0; again != 3; ++again) {  // each constructor call on its own, however many there are
            s.reserve.task_system(&s.game, &s.game.tasks_asked, &Game::make_tasks);
            CHECK(s.game.tasks.get<uint32_t>(0xf0) == q.made && s.game.tasks_asked == was);
        }
    }
    struct { std::array<uint32_t, 3> asked; bool changed, room; } fogs[] = {
        {{24, 24, 16}, true, true}, {{24, 24, 8}, false, false}, {{16, 16, 16}, false, false}, {{32, 32, 16}, false, true}, {{32, 32, 32}, false, true}};
    for (const auto& f : fogs) {
        Start s;
        std::memcpy(s.game.fog_asked.data + 0x20, f.asked.data(), 12);
        const auto was = s.game.fog_asked;
        s.reserve.fog_tiles(&s.game.fog, &s.game.fog_asked, &Game::make_fog);
        CHECK(s.game.fog_asked == was && (s.game.fog.get<uint32_t>(0x18) == 32) == (f.changed || f.asked[0] == 32));
        CHECK(s.game.fog.get<uint32_t>(0x20) == f.asked[2]);
        s.world();
        // without its tiles a second view goes without fog, and only that
        CHECK(s.read().fog == uint32_t(f.room) && s.read().state == KILN_RENDER_VIEWS_READY && bool(s.read().detail[0]) != f.room);
    }
    // a description Kiln cannot read is the game's own business
    Start s(1, true, false);
    s.host.readable = false;
    s.reserve.task_system(&s.game, &s.game.tasks_asked, &Game::make_tasks);
    CHECK(s.game.tasks.get<uint32_t>(0xf0) == 32 && !s.host.writes);
}

// The renderer's settings: the previews' own raise stays what it was, the request adds only what is missing.
void root_settings() {
    struct { uint32_t scenes, limit, made, drawn, extra; } rows[] = {
        {2, 64, 32, 32, 30}, {2, 32, 32, 32, 30}, {2, 8, 8, 8, 6}, {4, 4, 4, 4, 2}, {2, 2, 4, 4, 0}, {2, 3, 4, 4, 0}, {8, 8, 8, 8, 6}};
    for (const auto& r : rows) {
        Start s(1, true, false);
        s.game.config.put(0x50, r.scenes), s.game.config.put(0x54, r.limit);
        s.boot();
        s.world();
        CHECK(s.game.root.get<uint32_t>(0x240) == r.made && s.game.root.get<uint32_t>(0x300) == r.drawn);
        CHECK(s.read().state == KILN_RENDER_VIEWS_READY);
        // what the previews may hold is their own rule's answer, whatever was asked here
        uint32_t held = 0;
        while (s.ledger.preview()) ++held;
        CHECK(held == r.extra);
    }
    // not asked: the previews' raise alone, and no more reads of the settings than that
    Start none(0);
    CHECK(none.game.root.get<uint32_t>(0x240) == 32 && !none.host.reads && !none.host.writes);
    uint32_t held = 0;
    while (none.ledger.preview()) ++held;
    CHECK(held == 30);
}

// ---- one count ----
void contention() {
    // the previews first: the last scene is theirs, and the second view is told so
    Start s(1, true, false);
    s.game.config.put<uint32_t>(0x54, 4);
    s.boot();
    s.world();
    const auto a = s.ledger.preview(), b = s.ledger.preview();
    CHECK(a && b && a != b && !s.ledger.preview());
    CHECK(s.reserve.open().reason == KILN_RENDER_VIEWS_SCENES && s.read().state == KILN_RENDER_VIEWS_OFF && !s.read().room);
    CHECK(s.ledger.give(b));
    const auto c = s.reserve.open();
    CHECK(c.ticket && !c.reason && !s.ledger.preview());  // the freed one went to the view: no preview gets it as well
    CHECK(s.ledger.counts().pending == 1 && s.read().views == 1 && s.read().previews == 1);
    // one was asked for: one at a time
    CHECK(!s.reserve.open().ticket);
    CHECK(!s.ledger.retire(c.ticket) && s.ledger.commit(c.ticket) && !s.ledger.commit(c.ticket));
    CHECK(!s.ledger.give(c.ticket) && s.ledger.counts().active == 1);  // the game draws it: not free by a word
    CHECK(s.ledger.retire(c.ticket) && !s.ledger.preview() && !s.reserve.open().ticket);  // still the game's until it is given back
    CHECK(s.ledger.give(c.ticket) && !s.ledger.give(c.ticket));
    CHECK(s.ledger.preview() && s.ledger.counts().free() == 0);

    // the view first, not made after all: the scene is back
    Start t;
    t.world();
    const auto d = t.reserve.open();
    CHECK(d.ticket && t.ledger.give(d.ticket) && !t.ledger.counts().views() && !t.ledger.commit(d.ticket));

    // a new renderer: what the old one's owners still hold means nothing in the new count
    const auto e = t.reserve.open();
    const auto p = t.ledger.preview();
    CHECK(e.ticket && p);
    t.boot();
    CHECK(!t.ledger.counts().views() && !t.ledger.counts().previews && !t.ledger.commit(e.ticket) && !t.ledger.give(p) && !t.ledger.give(e.ticket));
}

void shortages() {
    Start s;
    s.world();
    s.game.tasks.put<uint32_t>(0xe0, 43);
    CHECK(s.reserve.open().ticket);
    Start t;
    t.world();
    t.game.tasks.put<uint32_t>(0xe0, 44);  // four free, five needed: a hosted world's server holds the rest
    CHECK(t.reserve.open().reason == KILN_RENDER_VIEWS_QUEUES && t.read().state == KILN_RENDER_VIEWS_OFF && !t.ledger.counts().views());
    CHECK(t.reserve.joins());
    t.game.tasks.put<uint32_t>(0xe0, 48);
    CHECK(!t.reserve.joins());
    t.game.tasks.put<uint32_t>(0xe0, 8);
    CHECK(t.reserve.open().ticket);  // free again: nothing remembered the shortage
    t.game.tasks.put<uint32_t>(0xe0, 60);
    CHECK(t.read().reason == KILN_RENDER_VIEWS_LAYOUT);  // more in use than there are: not the number it is taken for

    // the most views in a frame: the game draws one more than its number says and then nothing, without a word
    Start l(1, true, false);
    l.game.config.put<uint32_t>(0x54, 4);
    l.boot();
    l.world();
    CHECK(l.reserve.draws() == KILN_RENDER_VIEWS_OK);
    l.game.root.put<uint32_t>(0x304, 4);
    CHECK(l.reserve.draws() == KILN_RENDER_VIEWS_LIMIT); // leave the game's last draw for the player
    l.game.root.put<uint32_t>(0x304, 5);
    CHECK(l.reserve.draws() == KILN_RENDER_VIEWS_LIMIT);
    l.game.root.put<uint32_t>(0x300, 1);  // two views in a frame: the world and the inventory's character
    CHECK(l.reserve.open().reason == KILN_RENDER_VIEWS_LIMIT && l.read().reason == KILN_RENDER_VIEWS_LIMIT && l.read().detail[0]);
    l.game.root.put<uint32_t>(0x300, 2);
    CHECK(l.reserve.open().ticket);

    Start h;
    h.world();
    h.host.hangs = true;
    CHECK(h.reserve.open().reason == KILN_RENDER_VIEWS_DEVICE && std::string(h.read().detail) == "this card hung" && !h.read().room);
    CHECK(h.host.checked == uintptr_t(&h.game.view));  // state +0xa8 belongs to ViewCreate's result, not the model scene
    h.host.hangs = false;  // the player's setting, or another upscaler: no restart needed for the room is there
    CHECK(h.reserve.open().ticket);
}

void refused_starts() {
    static const Game before;
    Machine host;
    Ledger ledger;
    host.found = false;
    Reserve reserve(host, ledger);
    reserve.start(1, true);
    CHECK(!reserve.armed() && !host.links && host.lines == 1);
    KilnRenderViews v{};
    v.size = sizeof v;
    reserve.read(v);
    CHECK(v.state == KILN_RENDER_VIEWS_OFF && v.reason == KILN_RENDER_VIEWS_UNSUPPORTED && std::string(v.detail).find("FogTilesCreate") != std::string::npos);

    for (int at = 0; at != int(Link::count); ++at) {  // all links or none
        Machine m;
        Ledger l;
        m.refuse = at;
        Reserve r(m, l);
        r.start(1, true);
        CHECK(!r.armed() && !m.links && m.in.empty() && r.open().reason == KILN_RENDER_VIEWS_UNSUPPORTED);
        Game g;
        r.task_system(&g, &g.tasks_asked, &Game::make_tasks);
        CHECK(g.tasks.get<uint32_t>(0xf0) == 32 && g.tasks_asked == before.tasks_asked && !m.writes);
    }
    Start off(1, false);
    CHECK(!off.host.links && !off.host.preflights && off.read().reason == KILN_RENDER_VIEWS_SWITCHED_OFF && off.game.tasks.get<uint32_t>(0xf0) == 32);

}

// More than one: nobody has tried it, so a line says so, and there is room for as many as the game's numbers carry.
void several() {
    Start one;
    CHECK(one.host.lines == 1);
    Start two(2);
    CHECK(two.host.lines == 2 && two.host.last.find("2 second views") != std::string::npos);
    two.world();
    CHECK(two.read().requested == 2 && two.read().room == 2 && !two.read().views);
    const auto a = two.reserve.open(), b = two.reserve.open();
    CHECK(a.ticket && b.ticket && a.ticket != b.ticket && two.reserve.open().reason == KILN_RENDER_VIEWS_SCENES);
    CHECK(two.read().state == KILN_RENDER_VIEWS_READY && two.read().room == 2 && two.read().views == 2 && !two.read().reason);
    CHECK(two.ledger.give(b.ticket) && two.read().room == 2 && two.read().views == 1);

    // the queues decide: 48 made, 36 in use. Two fit, and one that is being made has not taken its five yet
    Start q(4);
    q.world();
    q.game.tasks.put<uint32_t>(0xe0, 36);
    CHECK(q.read().room == 2);
    const auto c = q.reserve.open(), d = q.reserve.open();
    CHECK(c.ticket && d.ticket && q.reserve.open().reason == KILN_RENDER_VIEWS_QUEUES && q.read().room == 2);
    CHECK(q.ledger.commit(c.ticket) && q.ledger.commit(d.ticket));  // made: the game counts their queues now
    q.game.tasks.put<uint32_t>(0xe0, 46);
    CHECK(q.reserve.open().reason == KILN_RENDER_VIEWS_QUEUES && q.read().room == 2 && q.read().state == KILN_RENDER_VIEWS_READY);

    // a renderer whose own settings allow few: the scenes a preview and the views need, and no more
    Start few(3, true, false);
    few.game.config.put<uint32_t>(0x54, 2);
    few.boot();
    few.world();
    CHECK(few.game.root.get<uint32_t>(0x240) == 8 && few.game.root.get<uint32_t>(0x300) == 8 && few.read().room == 3);

    Start many(1000);  // the number is asked, and what 48 queues carry is the end of it
    many.world();
    CHECK(many.read().requested == 1000 && many.read().room == 8 && many.game.root.get<uint32_t>(0x240) == 32);
    many.game.tasks.put<uint32_t>(0xe0, 3);
    CHECK(many.read().room == 9);
}

void actual_room() {
    Start s(4);
    s.game.root.put<uint32_t>(0x240, 4);  // the engine could make fewer than its description asked for
    s.world();
    CHECK(s.read().scenes == 4 && s.read().room == 2);
    s.game.root.put<uint64_t>(0x258, 4);  // all scenes in use, including a scene outside Kiln
    CHECK(!s.reserve.open().ticket && s.read().reason == KILN_RENDER_VIEWS_SCENES);
    s.game.root.put<uint64_t>(0x258, 3);
    CHECK(s.read().room == 1);
    s.game.root.put<uint64_t>(0x258, 2);
    CHECK(s.ledger.preview() && s.reserve.open().ticket && !s.ledger.preview() && !s.reserve.open().ticket);
    s.boot();
    World old;
    CHECK(!s.reserve.world(&old) && !s.reserve.open().ticket);  // stale renderer
}

void rebind() {
    Start s;
    s.world();
    World old;
    CHECK(s.reserve.world(&old));
    s.reserve.scene_bind(&s.game.scene, &s.game.nothing, [&](void*, const void*) {
        World stale;
        CHECK(!s.reserve.world(&stale) && s.reserve.epoch() != old.epoch);
    });
    CHECK(!s.reserve.world(&old));
}

void setting() {
    const auto of = [](const char* json, const char* env = nullptr) { return second_view_setting(json, env); };
    const char* automatic[] = {"", "{}", "[]", "no json", "{\"graphics\": 1}", "{\"graphics\": {}}", "{\"graphics\": {\"secondView\": true}}",
                               "{\"graphics\": {\"secondView\": \"On\"}}", "{\"graphics\": {\"secondView\": \"auto\"}}", "{\"secondView\": \"off\"}"};
    for (const char* json : automatic) CHECK(of(json) == Setting::automatic);
    CHECK(of("{\"graphics\": {\"secondView\": \"on\"}}") == Setting::on);
    CHECK(of("{ // a comment\n \"graphics\": {\"secondView\": \"off\"}}") == Setting::off);
    CHECK(of("{\"graphics\": {\"secondView\": \"off\"}}", "on") == Setting::on && of("", "off") == Setting::off);
    CHECK(of("{\"graphics\": {\"secondView\": \"off\"}}", "yes") == Setting::off && of("{\"graphics\": {\"secondView\": \"off\"}}", "") == Setting::off);
    CHECK(card_hung("AMD Radeon RX 7900 XTX") && !card_hung("AMD Radeon RX 7900 XT") && !card_hung("AMD Radeon RX 9070 XT") && !card_hung(""));
}

void worlds() {
    Start s;
    s.world();
    World w;
    CHECK(s.reserve.world(&w));
    const auto first = w.epoch;
    void* preview = &s.game.preview;
    s.reserve.view_destroy(&preview, &Game::destroy);
    CHECK(!preview && s.reserve.world(&w) && w.epoch == first);
    void* view = &s.game.view;
    bool gone_before = false;
    s.reserve.view_destroy(&view, [&](void** v) {
        World during;
        gone_before = !s.reserve.world(&during);  // the copies are gone before the game frees what they point to
        // the game lets go of the scene while it destroys the view
        s.reserve.scene_bind(&s.game.scene, &s.game.nothing, &Game::bind);
        *v = nullptr;
    });
    CHECK(gone_before && !view && !s.reserve.world(&w) && s.read().state == KILN_RENDER_VIEWS_WAITING && s.reserve.epoch() > first);
    s.world();
    CHECK(s.reserve.world(&w) && w.epoch > first);
    s.reserve.scene_bind(&s.game.scene, &s.game.nothing, &Game::bind);  // joined to nothing: no template
    CHECK(!s.reserve.world(&w));

    // a view that could not be made, and one that is not laid out as known
    Start f;
    f.reserve.view_create(&f.game.result, &f.game.root, &f.game.players, [](void* r, void*, void*) {
        static_cast<Block<16>*>(r)->put<uint8_t>(0, 1);
        return r;
    });
    CHECK(!f.reserve.world(&w) && f.read().state == KILN_RENDER_VIEWS_WAITING);
    f.reserve.view_create(&f.game.result, &f.game.root, &f.game.players, [](void* r, void* root, void* d) {
        Game::make_view(r, root, d);
        Game::now->scene.put<uintptr_t>(0x18, 0x5000);
        return r;
    });
    CHECK(f.read().reason == KILN_RENDER_VIEWS_LAYOUT && !f.reserve.world(&w));
}
}  // namespace

int main() {
    no_consumer();
    raised();
    unwinds();
    other_numbers();
    root_settings();
    contention();
    shortages();
    refused_starts();
    actual_room();
    rebind();
    several();
    setting();
    worlds();
    std::puts("view reserve: PASS");
}
