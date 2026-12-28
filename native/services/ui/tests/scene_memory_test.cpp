// SPDX-License-Identifier: MIT
// Memory for a second view of the world (scene_memory.h) over a stand-in of the game's allocators: the renderer's pool with a
// fixed room, the general memory behind it with the game's own rule for who may have it, the strict way in, and a scene that
// makes its terrain's tree. First of all a game with no second view: no link, no read, no question to Windows, no allocation.
#include <cstdio>
#include <cstdlib>
#include <memory>
#include <mutex>
#include <new>
#include <set>
#include <string>
#include <type_traits>
#include <vector>

#include "../scene_memory.h"

static std::atomic<unsigned> allocations{};
void* operator new(std::size_t bytes) {
    if (void* p = std::malloc(bytes ? bytes : 1)) { ++allocations; return p; }
    throw std::bad_alloc{};
}
void operator delete(void* p) noexcept { std::free(p); }
void operator delete(void* p, std::size_t) noexcept { std::free(p); }

#define CHECK(c) do { if (!(c)) { std::printf("FAIL %s:%d: %s\n", __FILE__, __LINE__, #c); std::exit(1); } } while (0)

namespace {
using namespace kui::wview;

// ---- Windows' pages ----
struct Pages {
    static inline std::mutex mu;
    static inline std::set<void*> out;
    static inline int64_t room = INT64_MAX;  // how many more there are
    static void* take(size_t bytes) {
        std::lock_guard lock(mu);
        if (room <= 0) return nullptr;
        --room;
        void* p = std::aligned_alloc(TreeMemory::kAligned, (bytes + TreeMemory::kAligned - 1) & ~(TreeMemory::kAligned - 1));
        CHECK(p);
        std::memset(p, 0, bytes);
        out.insert(p);
        return p;
    }
    static void give(void* p) {
        std::lock_guard lock(mu);
        CHECK(out.erase(p) == 1);  // exactly what was taken, once
        std::free(p);
    }
};

// ---- the game's allocator, as its own code calls it: a table of five functions behind the first word ----
struct Table {
    void* (*destroy)(void*, uint32_t);
    void* (*allocate)(void*, uint64_t, uint64_t, uint8_t, uint8_t);
    void (*release)(void*, void*, uint8_t);
    uint8_t* (*option)(void*, uint8_t*);
    uint8_t* (*flags)(void*, uint8_t*);
};
const Table& table(void* allocator) { return **static_cast<const Table**>(allocator); }

struct Answer { uintptr_t at = 0, bytes = 0, third = 0; };
struct Call { void* self; uint64_t bytes, alignment; uint8_t flags, extra; };

// kiln-game-value: not a game value: a stand-in's own layout, the shape sigdb records for client 27410447
struct Pool {
    void* table = nullptr;
    char name_[8]{};
    const char* name = nullptr;
    uint64_t length = 0;
    char gap[0x50]{};
    uint8_t flags = 0;
    char gap2[0x47]{};
    uint64_t spilled = 0, peak = 0;
    uint32_t count = 0, peak_count = 0;
    char gap3[0x28]{};
    uint32_t spin = 0;
    char gap4[12]{};
    uint8_t frozen = 0;
    std::atomic<unsigned> returned{0};
    // the stand-in's own from here on
    uint32_t lock = 0;
    int64_t room = 0;
    Pool* general = nullptr;
    explicit Pool(const char* n, uint8_t f = 0x80) : name(n), length(std::strlen(n)), flags(f) {}
};
static_assert(offsetof(Pool, name) == 0x10 && offsetof(Pool, flags) == 0x70 && offsetof(Pool, spilled) == 0xb8);

struct Host final : MemoryHost {
    Pool* general = nullptr;
    unsigned links = 0, lines = 0;
    std::atomic<unsigned> reads{0}, asked{0};  // the game's workers ask too
    std::set<unsigned> in;
    bool known = true, readable = true;
    int refuse = -1;
    std::atomic<uint64_t> free{8ull << 30};
    std::string last;
    std::mutex* pools = nullptr;  // for the thread checker: in the game Kiln reads one aligned word and takes no lock of the game's
    bool read(void* out, uintptr_t at, size_t n) override {
        ++reads;
        const auto lock = pools ? std::unique_lock(*pools) : std::unique_lock<std::mutex>();
        return readable && at > 4096 && (std::memcpy(out, reinterpret_cast<const void*>(at), n), true);
    }
    bool layout(MemoryLayout& out) override {
        out = {0x10, 0x18, 0x70, 0xb8, 0xa80, offsetof(Pool, spin), offsetof(Pool, frozen), uintptr_t(&general)};
        return known;
    }
    uint64_t left() override { return ++asked, free.load(); }
    bool attach(MemoryLink l) override {
        if (int(l) == refuse) return false;
        ++links;
        return in.insert(unsigned(l)).second;
    }
    void detach(MemoryLink l) override { --links; CHECK(in.erase(unsigned(l)) == 1); }
    void log(int, const char* line) override { ++lines; last = line; }
};

struct World {
    Host host;
    std::unique_ptr<TreeMemory> tree = std::make_unique<TreeMemory>(&Pages::take, &Pages::give);
    SceneMemory memory{host, *tree};
    Pool general{"Fallback", 2}, render{"Game_Render"}, sound{"Game_Audio"};
    Table vtable{};
    uint64_t rounding = 0;
    void* root[4]{&render};
    alignas(8) uint8_t scene[0xb00]{};
    std::vector<Call> calls;
    std::mutex mu;
    bool ended = false;  // the game's own "out of memory", which it does not come back from
    bool general_empty = false;

    World() {
        host.general = &general;
        general.table = &vtable;
        vtable.release = [](void* pool, void* ptr, uint8_t flags) {
            CHECK(ptr && !flags);
            ++static_cast<Pool*>(pool)->returned;
        };
        render.general = sound.general = &general;
        calls.reserve(4096);
    }
    uintptr_t at() const { return reinterpret_cast<uintptr_t>(&root); }

    // build/TlsfAllocatorAllocInternal as read in client 27410447. `linked`: through Kiln's link, as every call goes while it is in.
    void* original(void* self, void* answer, uint64_t bytes, uint64_t alignment, uint8_t flags, uint8_t extra) {
        auto& p = *static_cast<Pool*>(self);
        auto& a = *static_cast<Answer*>(answer);
        {
            std::lock_guard lock(mu);
            calls.push_back({self, bytes, alignment, flags, extra});
        }
        CHECK(p.lock++ == 0 || self == &general);
        a = {};
        const bool fits = &p == &general ? !general_empty : p.room >= int64_t(bytes);
        if (fits) {
            if (&p != &general) p.room -= int64_t(bytes);
            a = {uintptr_t(0x10000) + calls.size() * 16, bytes + rounding, 7};
        } else if (!((p.flags | flags) & (kMayFail | kNoGeneral)) && p.general) {
            allocate(p.general, &a, bytes, alignment, uint8_t(flags & 8), extra);
            if (a.at) p.spilled += a.bytes;
        }
        --p.lock;
        if (p.frozen || (!a.at && !((p.flags | flags) & kMayFail))) ended = true;
        return answer;
    }
    void* allocate(void* self, void* answer, uint64_t bytes, uint64_t alignment, uint8_t flags, uint8_t extra) {
        const auto next = [this](void* s, void* a, uint64_t b, uint64_t al, uint8_t f, uint8_t e) { return original(s, a, b, al, f, e); };
        return host.in.count(unsigned(MemoryLink::pool_allocate)) ? memory.pool_allocate(self, answer, bytes, alignment, flags, extra, next)
                                                                   : next(self, answer, bytes, alignment, flags, extra);
    }
    // render/MemoryAllocateStrict: zeroed, and it may fail.
    uintptr_t strict(void* self, uint64_t bytes, uint8_t extra = 3) {
        Answer a;
        CHECK(allocate(self, &a, bytes, 16, 12, extra) == &a);
        return a.at;
    }
    uintptr_t ask(void* self, uint64_t bytes, uint8_t flags, uint8_t extra = 5) {
        Answer a;
        CHECK(allocate(self, &a, bytes, 64, flags, extra) == &a);
        return a.at;
    }
    KilnRenderViews read(uint32_t state = KILN_RENDER_VIEWS_READY, uint32_t views = 0) {
        KilnRenderViews v{};
        v.size = sizeof v, v.state = state, v.views = views, v.room = 1;
        memory.read(v);
        return v;
    }

    // render/BrickTreeCreate, as far as memory goes: a big array it may not get, then small ones it takes for granted.
    struct Bricks { void* allocator; void* parts[4]; };
    std::vector<std::unique_ptr<Bricks>> alive;
    void* pool_as_allocator = nullptr;
    Bricks* make_tree(void* allocator, void*) {
        auto b = std::make_unique<Bricks>(Bricks{allocator, {}});
        const auto& t = table(allocator);
        b->parts[0] = t.allocate(allocator, 768 << 10, 16, 4, 0);
        if (!b->parts[0]) return nullptr;
        b->parts[1] = t.allocate(allocator, 100, 8, 8, 0);
        b->parts[2] = t.allocate(allocator, 4096, 256 << 10, 12, 1);
        if (!b->parts[1] || !b->parts[2]) {
            clear(*b);
            return nullptr;
        }
        alive.push_back(std::move(b));
        return alive.back().get();
    }
    static void clear(Bricks& b) {
        for (void* p : b.parts)
            if (p) table(b.allocator).release(b.allocator, p, 0);
    }
    void end_tree(void* tree) {
        for (auto it = alive.begin(); it != alive.end(); ++it)
            if (it->get() == tree) {
                clear(**it);
                alive.erase(it);
                return;
            }
    }
    void* tree_link(void* allocator, void* description) {
        const auto next = [this](void* a, void* d) -> void* { return make_tree(a, d); };
        return host.in.count(unsigned(MemoryLink::tree_create)) ? memory.tree_create(allocator, description, next) : next(allocator, description);
    }
    // the game makes a scene: it writes down whichever tree it got
    uintptr_t make_scene(void* allocator, bool wants = true) {
        void* t = wants ? tree_link(allocator, nullptr) : nullptr;
        std::memcpy(scene + 0xa80, &t, sizeof t);
        return reinterpret_cast<uintptr_t>(scene);
    }
};

// The renderer's allocator as the tree sees it: the pool above behind a table, full or not.
struct PoolAllocator {
    const Table* t;
    World* w;
    static void* allocate(void* self, uint64_t bytes, uint64_t, uint8_t flags, uint8_t) {
        auto& p = *static_cast<PoolAllocator*>(self);
        if (p.w->render.room < int64_t(bytes) && flags & 4) return nullptr;
        return Pages::take(size_t(bytes));
    }
    static void release(void*, void* at, uint8_t) { Pages::give(at); }
    static constexpr Table kTable{nullptr, &allocate, &release, nullptr, nullptr};
    explicit PoolAllocator(World& world) : t(&kTable), w(&world) {}
};

// ---- a game with no second view ----
void no_consumer() {
    World w;
    PoolAllocator pool(w);
    w.render.room = 1 << 20;
    const auto allocated = allocations.load();
    // asked for at the start or not: until a second view is prepared nothing of this is in the game
    for (const uint32_t state : {KILN_RENDER_VIEWS_NONE, KILN_RENDER_VIEWS_WAITING, KILN_RENDER_VIEWS_OFF}) {
        const auto v = w.read(state);
        CHECK(v.state == state && !v.reason && !v.terrain_bytes && !v.terrain_blocks && !v.moved && !v.moved_bytes && !v.empty && !v.holds);
    }
    CHECK(!w.host.links && !w.host.reads && !w.host.asked && !w.host.lines && allocations == allocated && !w.memory.held());
    // and were its links in, they would change nothing: one call for each call, the same answer, the player's own tree
    w.host.in = {0, 1};
    CHECK(!w.strict(&w.render, 2 << 20) && w.calls.size() == 1 && w.calls[0].flags == 12);
    CHECK(w.ask(&w.render, 2 << 20, 0) && w.calls.size() == 3 && w.render.spilled == 2 << 20);  // the game's own way out
    SceneMemory::OwnTree none(w.memory);
    CHECK(!none);
    w.render.room = 1 << 30;
    const auto scene = w.make_scene(&pool);
    CHECK(w.alive.size() == 1 && w.alive[0]->allocator == &pool && !w.tree->counts().taken && none.result(scene) == Tree::foreign);
    CHECK(!w.host.reads && !w.host.asked && !w.host.lines && !w.ended);
    w.end_tree(w.alive[0].get());
    std::puts("scene memory: no second view: no links, reads, questions, lines or allocations, the game's own answers");
}

// ---- the full pool ----
void second_try() {
    World w;
    auto h = w.memory.hold(w.at(), bytes_of({}).total());
    CHECK(h && w.host.links == 2 && w.memory.held() == 1 && w.read().holds == 1);
    w.render.room = 1000;
    CHECK(w.strict(&w.render, 1000) && w.calls.size() == 1);  // fits: one call, as it came
    // full: the strict way in, and a direct request with other words
    const struct { uint8_t flags, second; } rows[] = {{12, 12}, {4, 4}, {0x84, 4}, {5, 4}};
    for (const auto& r : rows) {
        w.calls.clear();
        CHECK(w.ask(&w.render, 1000, r.flags, 9));
        CHECK(w.calls.size() == 2);
        CHECK(w.calls[1].self == &w.general && w.calls[1].bytes == 1000 && w.calls[1].alignment == 64 && w.calls[1].flags == r.second && w.calls[1].extra == 9);
    }
    auto v = w.read();
    CHECK(v.moved == 4 && v.moved_bytes == 4000 && !v.empty && w.render.spilled == 4000);
    CHECK(w.render.peak == 4000 && w.render.peak_count == 4 && w.render.count == 4);
    // what is not this shortage: the answer stands, and nothing is asked twice
    const auto untouched = [&](void* self, uint64_t bytes, uint8_t flags, uint32_t empty) {
        w.calls.clear();
        const auto before = w.read().empty;
        CHECK(!w.ask(self, bytes, flags) && w.calls.size() == 1 && w.read().empty == before + empty);
    };
    untouched(&w.sound, 1000, 12, 0);                                  // another pool
    untouched(&w.render, 1000, 6, 0);                                  // from this pool only: the caller means it
    w.render.room = -1;
    untouched(&w.render, 0, 12, 0);                                    // nothing was asked for
    untouched(&w.render, kMostRequest + 1, 12, 1);
    CHECK(w.ask(&w.render, kMostRequest, 12));                         // 64 MiB, and not a byte more
    w.general.frozen = 1;
    untouched(&w.render, 1000, 12, 1);
    w.general.frozen = 0;
    w.render.spilled = kMostSpilled + 1;
    CHECK(!w.ask(&w.render, 1000, 12) && w.general.returned == 1);
    w.render.spilled = kMostSpilled - 1000;
    w.rounding = 8;
    CHECK(!w.ask(&w.render, 1000, 12) && w.general.returned == 2 && w.render.spilled == kMostSpilled - 1000);
    w.render.spin = 17;
    CHECK(!w.ask(&w.render, 992, 12) && w.render.spin == 17 && w.general.returned == 3);
    w.render.spin = 0;
    CHECK(w.ask(&w.render, 992, 12) && w.render.spilled == kMostSpilled && w.render.peak == kMostSpilled);
    w.rounding = 0;
    CHECK(!w.ask(&w.render, 1, 12) && w.general.returned == 4);
    w.render.spilled = 0;
    w.render.flags = 0x80 | kMayFail;                                  // a pool that never takes general memory
    untouched(&w.render, 1000, 12, 1);
    w.render.flags = 0x80;
    w.host.free = 2 * 1000 + kKeepFree - 1;
    untouched(&w.render, 1000, 12, 1);
    w.host.free = 2 * 1000 + kKeepFree;
    CHECK(w.ask(&w.render, 1000, 12));
    w.host.readable = false;
    untouched(&w.render, 1000, 12, 1);
    w.host.readable = true;
    CHECK(!w.ended);
    // the second answer is empty too: that is what the caller gets, and there is no third
    w.general_empty = true;
    w.calls.clear();
    const auto before = w.read();
    CHECK(!w.ask(&w.render, 1000, 12) && w.calls.size() == 2 && w.read().empty == before.empty + 1 && w.read().moved == before.moved);
    CHECK(!w.ended);  // commit disappeared between the estimate and the retry
    w.general_empty = false;
    // a request that takes general memory by itself is the game's own business
    w.calls.clear();
    CHECK(w.ask(&w.render, 1000, 8) && w.calls.size() == 2 && w.read().moved == before.moved);
    CHECK(!w.render.lock && !w.general.lock && !w.render.spin);
    h.end();
    CHECK(!w.host.links && w.host.lines == 1 && w.host.last.find("stayed empty") != std::string::npos && !w.memory.held());
    w.calls.clear();
    CHECK(!w.ask(&w.render, 1000, 12) && w.calls.size() == 1);  // the view is gone: the game as it always is
    h.end();  // twice is once
    CHECK(!w.host.links && w.host.lines == 1);
    // A worker can be returning from the old link while a new view is already in the same renderer.
    auto old = w.memory.hold(w.at(), 0);
    SceneMemory::Hold fresh;
    Answer a;
    auto crossing = [&](void* s, void* out, uint64_t b, uint64_t al, uint8_t f, uint8_t e) {
        if (s == &w.render) {
            old.end();
            fresh = w.memory.hold(w.at(), 0);
        }
        return w.original(s, out, b, al, f, e);
    };
    w.memory.pool_allocate(&w.render, &a, 100, 16, 12, 0, crossing);
    CHECK(fresh && !a.at);
    fresh.end();
}

// The game's own workers ask while a second view is there, from every thread at once.
void workers() {
    World w;
    auto h = w.memory.hold(w.at(), 0);
    std::atomic<unsigned> got{0};
    std::vector<std::thread> all;
    std::mutex one;  // the stand-in's pool is no more thread-safe than the game's behind its lock
    w.host.pools = &one;
    for (int t = 0; t != 4; ++t)
        all.emplace_back([&] {
            for (int i = 0; i != 200; ++i) {
                Answer a;
                const auto next = [&](void* s, void* o, uint64_t b, uint64_t al, uint8_t f, uint8_t e) {
                    std::lock_guard lock(one);
                    return w.original(s, o, b, al, f, e);
                };
                w.memory.pool_allocate(&w.render, &a, 100, 16, 12, 0, next);
                got += a.at != 0;
            }
        });
    for (auto& t : all) t.join();
    w.host.pools = nullptr;
    const auto v = w.read();
    CHECK(got && got + w.general.returned == 800 && v.moved == got && v.moved_bytes == got * 100 && v.empty == 800 - got);
    CHECK(w.render.count == got && w.render.spilled == got * 100 && !w.ended && !w.render.spin);
}

void holds() {
    World w;
    {
        auto a = w.memory.hold(w.at(), 0);
        auto b = w.memory.hold(w.at(), 0);
        CHECK(a && b && w.host.links == 2 && w.memory.held() == 2);
        a.end();
        w.render.room = 0;
        CHECK(w.host.links == 2 && w.strict(&w.render, 64));  // the other view is still there
        void* newer[4]{&w.render};
        CHECK(w.memory.hold(reinterpret_cast<uintptr_t>(&newer), 0).reason() == KILN_RENDER_VIEWS_LAYOUT && w.memory.held() == 1);
        auto c = std::move(b);
        CHECK(!b && c && w.memory.held() == 1);
        c = SceneMemory::Hold{};
        CHECK(!w.host.links && !w.memory.held());
    }
    CHECK(!w.host.links && w.host.lines == 1);
    // refused: nothing stays behind
    const auto refused = [&](uint32_t reason) {
        const auto h = w.memory.hold(w.at(), 1 << 20);
        CHECK(!h && h.reason() == reason && !w.host.links && !w.memory.held() && w.host.in.empty());
    };
    w.host.free = (1 << 20) + kKeepFree - 1;
    refused(KILN_RENDER_VIEWS_MEMORY);
    auto v = w.read();
    CHECK(v.state == KILN_RENDER_VIEWS_OFF && v.reason == KILN_RENDER_VIEWS_MEMORY && !v.room && v.detail[0]);
    CHECK(w.read(KILN_RENDER_VIEWS_READY, 1).state == KILN_RENDER_VIEWS_READY);  // one that is there stays there
    w.host.free = 8ull << 30;
    CHECK(bytes_of({UINT32_MAX, UINT32_MAX}).total() == UINT64_MAX && !w.memory.hold(w.at(), UINT64_MAX));
    CHECK(w.read().state == KILN_RENDER_VIEWS_READY);  // nothing remembers the shortage
    w.host.refuse = 0;
    refused(KILN_RENDER_VIEWS_UNSUPPORTED);
    w.host.refuse = 1;
    refused(KILN_RENDER_VIEWS_UNSUPPORTED);
    w.host.refuse = -1;
    w.host.known = false;
    refused(KILN_RENDER_VIEWS_UNSUPPORTED);
    w.host.known = true;
    w.host.readable = false;
    refused(KILN_RENDER_VIEWS_LAYOUT);
    w.host.readable = true;
    w.root[0] = &w.sound;  // whatever lies there, it is not the renderer's memory
    refused(KILN_RENDER_VIEWS_LAYOUT);
    w.root[0] = &w.render;
    CHECK(!w.memory.hold(0, 0) && w.memory.hold(w.at(), 1 << 20));
}

// ---- the tree ----
void own_tree() {
    World w;
    PoolAllocator pool(w);
    auto h = w.memory.hold(w.at(), 0);
    w.render.room = 700 << 10;  // too little for the first array, as in the game
    CHECK(w.memory.hold(w.at(), 0));
    uintptr_t scene = 0;
    {
        SceneMemory::OwnTree own(w.memory);
        CHECK(own && !SceneMemory::OwnTree(w.memory));  // one at a time
        std::thread([&] { CHECK(!w.tree_link(&pool, nullptr)); }).join();  // another thread's tree has nothing to do with it
        CHECK(!w.tree->counts().taken);
        scene = w.make_scene(&pool);
        CHECK(own.result(scene) == Tree::own && own.result(0) == Tree::foreign);
        CHECK(!w.tree_link(&pool, nullptr));  // the second one in the same call is not the view's
        void* players = &pool;
        std::memcpy(w.scene + 0xa80, &players, sizeof players);
        CHECK(own.result(scene) == Tree::foreign);
    }
    CHECK(w.alive.size() == 1 && w.alive[0]->allocator == w.tree->allocator());
    auto& b = *w.alive[0];
    auto c = w.tree->counts();
    CHECK(c.blocks == 3 && c.bytes == (768 << 10) + 100 + 4096 && !c.refused && w.read().terrain_blocks == 3 && w.read().terrain_bytes == c.bytes);
    CHECK(!(uintptr_t(b.parts[0]) % 16) && !(uintptr_t(b.parts[2]) % (256 << 10)));
    for (size_t i = 0; i != 768 << 10; ++i) CHECK(!static_cast<uint8_t*>(b.parts[0])[i]);
    std::memset(b.parts[2], 1, 4096);
    CHECK(w.tree->owns(b.parts[2]) && !w.tree->owns(nullptr) && !w.tree->owns(&w));
    CHECK(!w.tree_link(&pool, nullptr));  // the view is made: the next tree is the game's own again

    // the mod is gone, and Kiln's part with it; the game still has the tree and gives it back in its own time, on its own thread
    h.end();
    CHECK(!w.host.links);
    void* const old = b.parts[1];
    std::thread([&] { w.end_tree(&b); }).join();
    c = w.tree->counts();
    CHECK(!c.blocks && !c.bytes && c.taken == 3 && c.given == 3 && !c.foreign && Pages::out.empty());
    // given back twice, or never taken here: left alone, and counted
    const auto& t = table(w.tree->allocator());
    int other = 0;
    t.release(w.tree->allocator(), old, 0);
    t.release(w.tree->allocator(), &other, 0);
    t.release(w.tree->allocator(), nullptr, 0);
    CHECK(w.tree->counts().foreign == 2 && w.tree->counts().given == 3);
}

void tree_fails() {
    World w;
    PoolAllocator pool(w);
    w.render.room = 1 << 30;
    auto h = w.memory.hold(w.at(), 0);
    const uint32_t refused[] = {1, 3, 4};  // in all: with one page left the second block and the third are refused
    for (int64_t room = 0; room != 3; ++room) {  // Windows runs out at each of the tree's blocks
        Pages::room = room;
        SceneMemory::OwnTree own(w.memory);
        const auto scene = w.make_scene(&pool);
        CHECK(own.result(scene) == Tree::failed);
        const auto c = w.tree->counts();
        CHECK(!c.blocks && !c.bytes && c.refused == refused[room] && Pages::out.empty());
    }
    Pages::room = INT64_MAX;
    SceneMemory::OwnTree own(w.memory);
    CHECK(own.result(w.make_scene(&pool, false)) == Tree::absent);
    CHECK(own.result(w.make_scene(&pool)) == Tree::own);  // and after that it works as if nothing had been
    w.end_tree(w.alive[0].get());
    CHECK(Pages::out.empty());
}

// The allocator alone, as the game calls it.
void allocator_alone() {
    auto m = std::make_unique<TreeMemory>(&Pages::take, &Pages::give);
    void* a = m->allocator();
    const auto& t = table(a);
    uint8_t byte = 9;
    CHECK(t.option(a, &byte) == &byte && !byte && (byte = 9, t.flags(a, &byte)) == &byte && !byte && t.destroy(a, 1) == a);
    CHECK(!t.allocate(a, 16, 24, 8, 0) && !t.allocate(a, TreeMemory::kMostBlock + 1, 16, 8, 0) && !t.allocate(a, 16, 1ull << 40, 8, 0));
    CHECK(m->counts().refused == 3 && !m->counts().taken);
    void* none = t.allocate(a, 0, 0, 8, 0);
    CHECK(none && m->counts().bytes == 1);
    t.release(a, none, 0);
    std::vector<void*> all;
    for (uint32_t i = 0; i != TreeMemory::kRows; ++i) all.push_back(t.allocate(a, 64, 64, 8, 0));
    CHECK(std::set<void*>(all.begin(), all.end()).size() == TreeMemory::kRows && !t.allocate(a, 64, 64, 8, 0));  // as many as can be told apart
    for (void* p : all) t.release(a, p, 0);
    CHECK(!m->counts().blocks && !m->counts().bytes && Pages::out.empty());
    std::vector<std::thread> threads;
    for (int n = 0; n != 4; ++n)
        threads.emplace_back([&] {
            for (int i = 0; i != 300; ++i) {
                void* p = t.allocate(a, 200, 16, 8, 0);
                CHECK(p);
                std::memset(p, 1, 200);
                t.release(a, p, 0);
            }
        });
    for (auto& th : threads) th.join();
    CHECK(!m->counts().blocks && !m->counts().bytes && !m->counts().foreign && Pages::out.empty());
}

void costs() {
    constexpr auto own = bytes_of({});
    static_assert(own.shadows == 3u << 20 && own.picture == 1360 * 768 * 8);
    CHECK(own.total() < 20u << 20);
    ViewBlock b;
    b.shadow_maps = 6, b.shadow_size = 1536;  // the game's Ultra
    b.fog_tile = 8, b.fog_slices = 128;
    CHECK(bytes_of(b).shadows == 54u << 20 && bytes_of(b).fog > 4 * own.fog && bytes_of(b).picture == own.picture);
    b.width = 640, b.height = 512;
    CHECK(bytes_of(b).picture < own.picture);
    static_assert(std::is_trivially_destructible_v<TreeMemory>);  // nothing takes it down when the process ends
}
}  // namespace

int main() {
    no_consumer();
    second_try();
    workers();
    holds();
    own_tree();
    tree_fails();
    allocator_alone();
    costs();
    std::puts("scene memory: ok");
}
