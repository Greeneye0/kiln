// SPDX-License-Identifier: MIT
// The life of a second view of the world (second_view_core.h), its lens (second_view_lens.h), its size, rate and terrain
// (second_view_pace.h), over a machine that keeps a book of what was taken and fails where it is told to.
// First of all the frame nobody asked anything of: no link, no call into the game, no lock, no allocation.
#include <cstdio>
#include <cstdlib>
#include <functional>
#include <map>
#include <new>
#include <set>
#include <string>
#include <thread>

#include "../second_view_core.h"

static std::atomic<unsigned> allocations{};
void* operator new(std::size_t bytes) {
    if (void* p = std::malloc(bytes ? bytes : 1)) { ++allocations; return p; }
    throw std::bad_alloc{};
}
void operator delete(void* p) noexcept { std::free(p); }
void operator delete(void* p, std::size_t) noexcept { std::free(p); }

static unsigned checks = 0, failed = 0;
#define CHECK(c) do { ++checks; if (!(c) && ++failed <= 40) std::printf("FAIL %d: %s\n", __LINE__, #c); } while (0)

namespace {
using namespace kui::wview;

struct Book final : Machine {
    struct Slot { bool scene = false, pictures = false, view = false, joined = false; uint64_t drawn = 0; };
    std::map<uint32_t, Slot> slots;
    std::string trace;                       // one letter for each call that takes, gives, steps or draws
    unsigned calls = 0, touches = 0, ticks = 0, draws = 0, links_in = 0, links_out = 0, changes = 0;
    bool in = false, link_ok = true, lost_ = false, ending = false;  // ending: the player's view goes, nothing can wait
    uint64_t world_ = 7, done = 0, frame = 0;
    uint32_t reserve_answer = 0, picture_answer = 0, create_answer = 0, may = 0, feed_answer = 0, scenes = 2;
    Did join_answer = Did::yes, tick_answer = Did::yes, change_answer = Did::yes;
    bool draws_it = true, full = true, destroys = true, quiet_ = true;
    float ms = 2, free = -1;
    int64_t told = 0;
    Tree3 tree_{true, 1.f, 500, 1000};
    Drawing last;
    std::set<uint64_t> fed;
    std::vector<std::string> lines;
    std::function<void()> inside;            // runs in the middle of a drawing

    uint32_t links(bool on, const char** why) override {
        ++(on ? links_in : links_out);
        CHECK(on != in);
        in = on && link_ok;
        if (!link_ok && link_reason != KILN_RENDER_VIEWS_UNSUPPORTED) *why = "in the game's own words";
        return link_ok ? uint32_t(KILN_RENDER_VIEWS_OK) : link_reason;
    }
    uint32_t link_reason = KILN_RENDER_VIEWS_UNSUPPORTED;
    bool starves(uint32_t, uint64_t) override { ++asked_starving; return starving; }
    bool starving = false;
    unsigned asked_starving = 0;
    uint64_t world() override { ++calls; return world_; }
    bool lost() override { ++calls; return lost_; }
    uint32_t reserve(uint32_t s, KilnOwner, const KilnRenderView&, uint32_t, uint32_t, const char**) override {
        ++calls;
        uint32_t held = 0;
        for (auto& [n, x] : slots) held += x.scene;
        CHECK(!slots[s].scene);
        if (reserve_answer) return reserve_answer;
        if (held >= scenes) return KILN_RENDER_VIEWS_SCENES;
        trace += 'r';
        slots[s].scene = true;
        return 0;
    }
    uint32_t pictures(uint32_t s, KilnOwner, uint32_t, uint32_t, const char** why) override {
        CHECK(slots[s].scene && !slots[s].pictures);
        if (picture_answer) return *why = "no room for pictures", picture_answer;
        trace += 'p';
        slots[s].pictures = true;
        return 0;
    }
    uint32_t create(uint32_t s, const KilnRenderView&, uint32_t, uint32_t, const char**, bool&) override {
        CHECK(slots[s].pictures && !slots[s].view);
        if (create_answer) return create_answer;
        trace += 'c';
        slots[s].view = true;
        return 0;
    }
    Did join(uint32_t s, const char**) override {
        CHECK(slots[s].view && !slots[s].joined);
        if (join_answer == Did::yes) trace += 'j', slots[s].joined = true;
        return join_answer;
    }
    Did change(uint32_t s, const KilnRenderView&, uint32_t, uint32_t) override {
        CHECK(slots[s].joined && past(s));
        ++changes;
        return change_answer;
    }
    uint32_t may_draw(uint32_t s, uint64_t view, const char**) override {
        CHECK(slots[s].joined && (!view || fed.count(view)));
        return may;
    }
    Did tick(uint32_t s, const Shot&, const KilnRenderView&, int64_t ns, const char**) override {
        CHECK(slots[s].joined && !lost_);
        ++ticks, told = ns;
        return tick_answer;
    }
    void touch(uint32_t s, const Shot&, const KilnRenderView&) override { CHECK(slots[s].joined && !lost_); ++touches; }
    Tree3 tree(uint32_t) override { return tree_; }
    void draw(Drawing& d) override {
        CHECK(slots[d.slot].joined && !lost_);
        if (inside) inside();
        ++draws;
        d.drawn = draws_it, d.full = full;
        d.used_width = uint32_t(1360 * d.scale), d.used_height = uint32_t(768 * d.scale);
        if (d.drawn) slots[d.slot].drawn = frame;
        last = d;
    }
    bool past(uint32_t s) override { return done >= slots[s].drawn; }
    bool quiet(uint32_t) override { return quiet_; }
    bool destroy(uint32_t s) override {
        CHECK(slots[s].view && (past(s) || ending));
        trace += 'd';
        if (!destroys) return false;
        slots[s].view = slots[s].joined = false;
        return true;
    }
    void no_pictures(uint32_t s) override { CHECK(slots[s].pictures && !slots[s].view); trace += 'q'; slots[s].pictures = false; }
    void unreserve(uint32_t s) override { CHECK(slots[s].scene && !slots[s].pictures); trace += 'u'; slots[s] = {}; }
    int64_t clock_ns() override { return time += 250'000; }
    int64_t time = 0;
    float drawing_ms(uint32_t, uint64_t) override { return ms; }
    float free_ms() override { return free; }
    bool texture(KilnOwner, KilnHandle, uint64_t) override { return true; }
    uint32_t feed(KilnOwner, KilnHandle, uint64_t view, const char** why) override {
        if (feed_answer) return *why = "the texture ended", feed_answer;
        CHECK(fed.insert(view).second);
        return 0;
    }
    void unfeed(uint64_t view) override { fed.erase(view); }
    void log(int, const char* l) override { lines.push_back(l); }
    bool empty() const {
        for (auto& [n, s] : slots) if (s.scene || s.pictures || s.view || s.joined) return false;
        return fed.empty();
    }
};

struct Rig {
    Book book;
    SecondViews views{book};
    uint64_t now = 100000;
    void world_ends() { book.ending = true, views.world_ends(), book.ending = false; }
    // one frame of the game, 16 ms; the card is four frames behind
    void frame(unsigned n = 1) {
        while (n--) {
            now += 16;
            ++book.frame;
            book.done = book.frame > 4 ? book.frame - 4 : 0;
            views.step(now, 16'000'000);
            views.draw(now);
        }
    }
    KilnRenderViewState state(KilnHandle h, KilnOwner owner = 1) {
        KilnRenderViewState s{};
        s.size = sizeof s;
        CHECK(views.read(owner, h, &s) == KILN_OK);
        return s;
    }
    bool until(KilnHandle h, uint32_t state_, unsigned most = 8000) {
        while (most--) {
            if (state(h).state == state_) return true;
            frame();
        }
        return false;
    }
};
KilnRenderView view(KilnHandle texture = 50) {
    KilnRenderView v{};
    v.size = sizeof v;
    v.texture = texture;
    v.rotation[3] = 1;
    v.fov = 1;
    v.features = KILN_RENDER_VIEW_SHADOWS | KILN_RENDER_VIEW_FOG;
    v.shadow_maps = 3, v.shadow_size = 512, v.occlusion_scale = 0.5f;
    v.detail[0] = 16, v.detail[1] = 64, v.detail[2] = 96;
    v.flags = KILN_RENDER_VIEW_FIXED;
    return v;
}
KilnHandle make(Rig& r, const KilnRenderView& v = view(), KilnOwner owner = 1) {
    KilnHandle h = 0;
    CHECK(r.views.set(owner, 0, v, 1360, 768, &h) == KILN_OK && h);
    return h;
}

void nobody() {
    Rig r;
    const unsigned before = allocations;
    r.frame(1000);
    r.world_ends();
    r.views.retire(3);
    CHECK(allocations - before <= 1);  // the owner that ended, remembered
    CHECK(!r.book.calls && !r.book.links_in && !r.book.links_out && !r.book.ticks && !r.book.draws && !r.book.touches && r.book.lines.empty());
    CHECK(!r.views.armed());
}
void life() {
    Rig r;
    const auto h = make(r);
    CHECK(r.book.links_in == 1 && r.state(h).state == KILN_RENDER_VIEW_WAITING && r.state(h).age == UINT64_MAX);
    r.frame();
    CHECK(r.book.trace == "rpc" && r.state(h).state == KILN_RENDER_VIEW_MAKING);
    r.frame(10);
    CHECK(r.book.trace == "rpc");  // a breath between making and joining
    r.frame(10);
    CHECK(r.book.trace == "rpcj" && r.state(h).state == KILN_RENDER_VIEW_LOADING);
    CHECK(r.views.counts().open == 1 && !r.views.counts().live);  // the registry's views.open and views.live
    CHECK(r.until(h, KILN_RENDER_VIEW_LIVE));
    CHECK(r.views.counts().live == 1);
    r.frame(3);
    CHECK(r.book.fed.count(h));
    const unsigned ticks = r.book.ticks, draws = r.book.draws, touches = r.book.touches;
    const unsigned warm = allocations;
    r.frame(300);
    CHECK(allocations == warm);                              // nothing is allocated in a frame
    CHECK(r.book.draws - draws == 100 && r.book.ticks - ticks == 100);  // one in three, and no step without a drawing
    CHECK(r.book.touches - touches >= 150 && r.book.touches - touches <= 200);
    CHECK(r.book.told == 48'000'000);                        // the time of all three frames
    CHECK(r.book.last.view == h && !r.book.last.cut && !r.book.last.hold);
    const auto s = r.state(h);
    CHECK(s.drawn >= 100 && s.age <= 2 && s.every == 3 && s.used_width == 1360 && s.made == 1 && s.reason == 0 && !s.detail[0]);
    CHECK(s.drawing_ms > 1.9f && s.average_ms < 0.7f && s.step_ms == 0.25f && s.record_ms == 0.25f);
    CHECK(r.views.end(1, h) == KILN_OK && r.views.end(1, h) == KILN_ERR_NOT_FOUND);
    KilnRenderViewState gone{};
    CHECK(r.views.read(1, h, &gone) == KILN_ERR_NOT_FOUND && r.book.fed.empty());
    CHECK(!r.views.counts().open && !r.views.counts().live);  // over for the mod at once, before the game has taken it down
    r.frame(10);
    CHECK(r.book.trace == "rpcjdqu" && r.book.empty() && !r.views.counts().views && r.book.links_out == 1);
    const unsigned calls = r.book.calls;
    r.frame(100);
    CHECK(r.book.calls == calls);
}
void failures() {
    // each step of the making fails: what was there before it is back in the same frame, and it is tried again
    struct { uint32_t Book::*what; uint32_t answer; const char* trace; } steps[] = {
        {&Book::reserve_answer, KILN_RENDER_VIEWS_QUEUES, ""},
        {&Book::picture_answer, KILN_RENDER_VIEWS_FAILED, "ru"},
        {&Book::create_answer, KILN_RENDER_VIEWS_FAILED, "rpqu"},
    };
    for (const auto& s : steps) {
        Rig r;
        const auto h = make(r);
        r.book.*s.what = s.answer;
        r.frame();
        CHECK(r.book.trace == s.trace && r.book.empty() && r.state(h).reason == s.answer && r.state(h).detail[0]);
        r.frame(60);
        CHECK(r.book.trace == s.trace && r.book.lines.size() == 1);  // not in every frame, and one line in the log
        r.frame(10);
        r.book.*s.what = 0;
        r.frame(140);  // the second pause of a scene that was not made is twice the first
        CHECK(r.state(h).state != KILN_RENDER_VIEW_WAITING);
        CHECK(r.until(h, KILN_RENDER_VIEW_LIVE));
    }
    // Every scene costs the player a hitch. One that never works is tried less and less, and its reason stays there to be read.
    for (const bool stepping : {true, false}) {
        Rig r;
        const auto h = make(r);
        (stepping ? r.book.tick_answer : r.book.join_answer) = Did::wrong;
        r.frame(60 * 60 * 5);  // five minutes
        const auto tries = std::count(r.book.trace.begin(), r.book.trace.end(), 'c');
        CHECK(tries >= 8 && tries <= 12 && r.state(h).reason == KILN_RENDER_VIEWS_LAYOUT && r.state(h).detail[0]);
        CHECK(r.book.lines.size() <= 2 * size_t(tries));
        (stepping ? r.book.tick_answer : r.book.join_answer) = Did::yes;
        CHECK(r.until(h, KILN_RENDER_VIEW_LIVE));
        r.frame(6);
        r.book.tick_answer = Did::wrong;  // it worked: the next fault starts from the shortest pause again
        r.frame(3);
        r.book.tick_answer = Did::yes;
        r.frame(125);
        CHECK(r.state(h).state != KILN_RENDER_VIEW_WAITING);
    }
    {   // A join that failed does not mean the scene's workers are idle.
        Rig r;
        const auto h = make(r);
        r.book.join_answer = Did::wrong;
        r.book.quiet_ = false;
        r.frame(200);
        CHECK(r.book.trace == "rpc" && r.state(h).reason == KILN_RENDER_VIEWS_LAYOUT);
        r.book.quiet_ = true;
        r.frame();
        CHECK(r.book.trace == "rpcdqu");
    }
    {   // no free task queue in ten seconds: everything goes back, then again
        Rig r;
        const auto h = make(r);
        r.book.join_answer = Did::later;
        r.frame(600);
        CHECK(r.book.trace == "rpc");
        r.frame(60);
        CHECK(r.book.trace.substr(0, 6) == "rpcdqu" && r.state(h).reason == KILN_RENDER_VIEWS_QUEUES);
        r.book.join_answer = Did::wrong;
        r.frame(100);
        CHECK(r.state(h).reason == KILN_RENDER_VIEWS_LAYOUT);
        r.views.end(1, h);
        r.frame(10);
        CHECK(r.book.empty() && !r.views.counts().views);
    }
    {   // the scene shows something of the player's: it goes, it is not drawn again
        Rig r;
        const auto h = make(r);
        CHECK(r.until(h, KILN_RENDER_VIEW_LIVE));
        r.book.tick_answer = Did::wrong;
        const unsigned draws = r.book.draws;
        r.frame(6);
        CHECK(r.book.draws == draws);
        r.frame(6);
        CHECK(r.book.trace.find("dqu") != std::string::npos);
    }
    {   // no such functions on this build: said once, nothing tried
        Rig r;
        r.book.link_ok = false;
        const auto h = make(r);
        CHECK(r.state(h).reason == KILN_RENDER_VIEWS_UNSUPPORTED);
        make(r, view(51));
        CHECK(r.book.links_in == 1);
        r.views.retire(1);
        CHECK(!r.views.counts().views && !r.views.counts().linked);
    }
    {   // no room was made at this start: the reason and its words, also for the view that comes after
        Rig r;
        r.book.link_ok = false;
        r.book.link_reason = KILN_RENDER_VIEWS_NEEDS_RESTART;
        const auto h = make(r);
        const auto two = make(r, view(51));
        for (auto x : {h, two}) CHECK(r.state(x).reason == KILN_RENDER_VIEWS_NEEDS_RESTART && std::string(r.state(x).detail) == "in the game's own words");
        CHECK(r.book.links_in == 1);
    }
    {   // the player's own terrain waits and this view is hidden: its scene goes back, and comes when it is shown again
        Rig r;
        auto v = view();
        const auto h = make(r, v);
        CHECK(r.until(h, KILN_RENDER_VIEW_LIVE));
        r.book.starving = true;
        r.frame(200);
        CHECK(!r.book.asked_starving && r.state(h).state == KILN_RENDER_VIEW_LIVE);  // drawn: nobody asks
        v.flags |= KILN_RENDER_VIEW_HIDDEN;
        KilnHandle same = 0;
        CHECK(r.views.set(1, h, v, 1360, 768, &same) == KILN_OK && same == h);
        r.frame(100);
        CHECK(r.book.trace == "rpcj");
        r.frame(60);
        CHECK(r.book.trace == "rpcjdqu" && r.book.empty() && r.state(h).state == KILN_RENDER_VIEW_WAITING && r.state(h).detail[0]);
        r.book.starving = false;
        r.frame(2000);
        CHECK(r.book.trace == "rpcjdqu");
        v.flags &= ~KILN_RENDER_VIEW_HIDDEN;
        CHECK(r.views.set(1, h, v, 1360, 768, &same) == KILN_OK);
        CHECK(r.until(h, KILN_RENDER_VIEW_LIVE));
    }
    {   // hidden and nobody waits: it stays
        Rig r;
        auto v = view();
        const auto h = make(r, v);
        CHECK(r.until(h, KILN_RENDER_VIEW_LIVE));
        v.flags |= KILN_RENDER_VIEW_HIDDEN;
        KilnHandle same = 0;
        r.views.set(1, h, v, 1360, 768, &same);
        r.frame(2000);
        CHECK(r.book.trace == "rpcj" && r.state(h).state == KILN_RENDER_VIEW_LIVE);
    }
    {   // the game keeps the scene: nothing of it is given out again
        Rig r;
        const auto h = make(r);
        CHECK(r.until(h, KILN_RENDER_VIEW_LIVE));
        r.book.destroys = false;
        r.views.end(1, h);
        r.frame(10);
        CHECK(r.book.trace == "rpcjd" && r.views.counts().stranded == 1 && !r.views.counts().views);
        r.book.destroys = true;
        const auto two = make(r, view(51));
        r.frame(2);
        CHECK(r.views.counts().made == 1 && r.state(two).state == KILN_RENDER_VIEW_MAKING);
    }
    {   // the texture takes no pictures: not drawn for nobody
        Rig r;
        const auto h = make(r);
        r.book.feed_answer = KILN_RENDER_VIEWS_TEXTURE;
        while (r.state(h).reason != KILN_RENDER_VIEWS_TEXTURE) r.frame();
        const unsigned draws = r.book.draws, ticks = r.book.ticks;
        r.frame(29);
        CHECK(r.book.draws == draws && r.book.ticks == ticks);
        r.book.feed_answer = 0;
        CHECK(r.until(h, KILN_RENDER_VIEW_LIVE));
    }
}
void ends() {
    for (unsigned at = 0; at != 5; ++at) {  // the player's view goes at every stage of a life
        Rig r;
        const auto h = make(r);
        const unsigned frames[] = {0, 1, 20, 60, 2000};
        r.frame(frames[at]);
        r.world_ends();
        CHECK(r.book.empty() && r.state(h).state == KILN_RENDER_VIEW_WAITING && r.state(h).reason == KILN_RENDER_VIEWS_NO_WORLD);
        r.world_ends();
        r.book.world_ = 0;
        r.frame(200);
        CHECK(r.book.empty());
        r.book.world_ = 9;
        CHECK(r.until(h, KILN_RENDER_VIEW_LIVE) && r.state(h).made == (at ? 2u : 1u));
        r.views.end(1, h);
        r.world_ends();  // ended and still leaving
        CHECK(r.book.empty() && !r.views.counts().views && !r.views.counts().linked);
    }
    {   // between the step and the drawing
        Rig r;
        const auto h = make(r);
        CHECK(r.until(h, KILN_RENDER_VIEW_LIVE));
        do r.now += 16, ++r.book.frame, r.views.step(r.now, 1); while (!r.views.armed());
        const unsigned draws = r.book.draws;
        r.world_ends();
        r.views.draw(r.now);
        CHECK(r.book.draws == draws && r.book.empty());
        CHECK(r.until(h, KILN_RENDER_VIEW_LIVE));
        do r.now += 16, ++r.book.frame, r.views.step(r.now, 1); while (!r.views.armed());
        const unsigned more = r.book.draws;
        CHECK(r.views.end(1, h) == KILN_OK);
        r.views.draw(r.now);
        CHECK(r.book.draws == more);
    }
    {   // during the drawing, from another thread: nothing is freed under it
        Rig r;
        const auto h = make(r);
        CHECK(r.until(h, KILN_RENDER_VIEW_LIVE));
        r.book.inside = [&] { std::thread([&] { r.views.world_ends(); r.views.retire(1); }).join(); };
        const auto trace = r.book.trace;
        while (r.book.trace == trace && r.views.counts().views) r.frame(1), r.book.done = r.book.frame;
        r.book.inside = nullptr;
        r.frame(5);
        CHECK(r.book.trace == "rpcjdqu" && r.book.empty());
    }
    {   // the mod unloads: its views go, another mod's stay; what it asks for after that is refused
        Rig r;
        const auto a = make(r), b = make(r, view(51), 2);
        r.frame(700);
        CHECK(r.state(a).state == KILN_RENDER_VIEW_LIVE && r.state(b, 2).state == KILN_RENDER_VIEW_LIVE);
        r.views.retire(1);
        r.frame(10);
        CHECK(r.views.counts().views == 1 && r.views.counts().made == 1 && r.book.fed.size() == 1);
        KilnHandle h = 0;
        CHECK(r.views.set(1, 0, view(52), 1360, 768, &h) == KILN_ERR_REVOKED);
        CHECK(r.views.set(1, b, view(51), 1360, 768, &h) == KILN_ERR_REVOKED);
        CHECK(r.views.set(3, b, view(51), 1360, 768, &h) == KILN_ERR_NOT_FOUND && r.views.end(3, b) == KILN_ERR_NOT_FOUND);
        CHECK(r.state(b, 2).state == KILN_RENDER_VIEW_LIVE);
    }
    {   // the graphics card stops answering: nothing more is recorded or freed until the player's view goes
        Rig r;
        const auto h = make(r);
        CHECK(r.until(h, KILN_RENDER_VIEW_LIVE));
        r.book.lost_ = true;
        const unsigned draws = r.book.draws, touches = r.book.touches;
        const auto trace = r.book.trace;
        r.frame(50);
        CHECK(r.state(h).reason == KILN_RENDER_VIEWS_LOST && r.book.draws == draws && r.book.touches == touches && r.book.trace == trace);
        r.views.end(1, h);
        r.frame(50);
        CHECK(r.book.trace == trace);
        r.world_ends();
        CHECK(r.book.empty() && !r.views.counts().views);
    }
    {   // Neither a late card nor a busy worker admits a timeout into a blocking destructor.
        Rig r;
        const auto h = make(r);
        CHECK(r.until(h, KILN_RENDER_VIEW_LIVE));
        const unsigned drawn = r.book.draws;
        while (r.book.draws == drawn) r.frame();
        r.views.end(1, h);
        r.book.quiet_ = false;
        r.now += 60000;
        for (int i = 0; i != 100; ++i) r.views.step(r.now += 16, 0), r.views.draw(r.now);
        CHECK(!r.book.empty() && r.book.in && r.book.fed.empty() && r.views.counts().made == 1);
        r.book.done = r.book.frame;
        for (int i = 0; i != 20; ++i) r.views.step(r.now += 16, 0);
        CHECK(!r.book.empty());
        for (int i = 0; i != 20; ++i) r.views.step(r.now += 16, 0);
        CHECK(!r.book.empty());
        r.book.quiet_ = true;
        r.views.step(r.now += 16, 0);
        CHECK(r.book.empty());
    }
    {   // the process ends
        Rig r;
        const auto h = make(r);
        CHECK(r.until(h, KILN_RENDER_VIEW_LIVE));
        const unsigned draws = r.book.draws;
        r.views.shutdown();
        r.frame(20);
        KilnHandle out = 0;
        CHECK(r.book.draws == draws && r.views.set(1, 0, view(60), 1360, 768, &out) == KILN_ERR_UNAVAILABLE);
        (void)h;
    }
}
void wishes() {
    {   // hidden costs nothing; shown again it goes on where it was, without a new scene
        Rig r;
        auto v = view();
        const auto h = make(r, v);
        CHECK(r.until(h, KILN_RENDER_VIEW_LIVE));
        v.flags |= KILN_RENDER_VIEW_HIDDEN;
        KilnHandle out = 0;
        CHECK(r.views.set(1, h, v, 1360, 768, &out) == KILN_OK && out == h);
        const unsigned draws = r.book.draws, ticks = r.book.ticks, touches = r.book.touches;
        r.frame(500);
        CHECK(r.book.draws == draws && r.book.ticks == ticks && r.book.touches == touches && r.state(h).age >= 500);
        v.flags &= ~KILN_RENDER_VIEW_HIDDEN;
        r.views.set(1, h, v, 1360, 768, &out);
        r.frame(3);
        CHECK(r.book.draws == draws + 1 && r.book.told == kLongestStep && r.state(h).made == 1);
    }
    {   // other settings: only once the card is past the last drawing; refused ones mean another scene
        Rig r;
        auto v = view();
        const auto h = make(r, v);
        CHECK(r.until(h, KILN_RENDER_VIEW_LIVE));
        v.shadow_maps = 6;
        KilnHandle out = 0;
        r.views.set(1, h, v, 1360, 768, &out);
        r.frame(8);
        CHECK(r.book.changes == 1 && r.state(h).state == KILN_RENDER_VIEW_LIVE && r.state(h).made == 1);
        v.fov = 0.7f;
        r.views.set(1, h, v, 1360, 768, &out);
        r.frame(8);
        CHECK(r.book.changes == 1 && r.book.last.shot->fov == 0.7f);
        r.book.change_answer = Did::wrong;
        v.features |= KILN_RENDER_VIEW_WATER;
        r.views.set(1, h, v, 1360, 768, &out);
        r.frame(10);
        CHECK(r.book.trace == "rpcjdqurpc" && r.state(h).made == 2);
        CHECK(r.until(h, KILN_RENDER_VIEW_LIVE) && (r.state(h).features & KILN_RENDER_VIEW_WATER));
    }
    {   // a cut: asked for, or a move too far for one drawing; a far place loads again and shows nothing until it is there
        Rig r;
        auto v = view();
        const auto h = make(r, v);
        CHECK(r.until(h, KILN_RENDER_VIEW_LIVE));
        KilnHandle out = 0;
        r.frame(6);
        CHECK(!r.book.last.cut);
        v.flags |= KILN_RENDER_VIEW_CUT;
        r.views.set(1, h, v, 1360, 768, &out);
        const unsigned draws = r.book.draws;
        while (r.book.draws == draws) r.frame();
        CHECK(r.book.last.cut);
        r.frame(6);
        CHECK(!r.book.last.cut);
        v.flags &= ~KILN_RENDER_VIEW_CUT;
        v.position[0] = 20;
        r.views.set(1, h, v, 1360, 768, &out);
        r.frame(3);
        CHECK(r.book.last.cut && r.state(h).state == KILN_RENDER_VIEW_LIVE);
        v.position[0] = 500;
        r.views.set(1, h, v, 1360, 768, &out);
        r.frame(3);
        CHECK(r.book.last.cut && !r.book.last.view && r.book.last.hold && r.state(h).state == KILN_RENDER_VIEW_LOADING);
        CHECK(r.until(h, KILN_RENDER_VIEW_LIVE));
        r.frame(3);
        CHECK(r.book.last.view == h);
    }
    {   // two views: in turn, never both in one frame; a third waits for a scene and gets it
        Rig r;
        auto v = view();
        v.every = 1;
        const auto a = make(r, v);
        v.texture = 51;
        const auto b = make(r, v);
        CHECK(r.until(a, KILN_RENDER_VIEW_LIVE) && r.until(b, KILN_RENDER_VIEW_LIVE));
        const auto sa = r.state(a).drawn, sb = r.state(b).drawn;
        const unsigned draws = r.book.draws;
        r.frame(100);
        CHECK(r.book.draws - draws == 100 && r.state(a).drawn - sa == 50 && r.state(b).drawn - sb == 50);
        v.texture = 52;
        const auto c = make(r, v);
        r.frame(100);
        CHECK(r.state(c).reason == KILN_RENDER_VIEWS_SCENES);
        r.views.end(1, a);
        CHECK(r.until(c, KILN_RENDER_VIEW_LIVE));
        KilnHandle out = 0;
        CHECK(r.views.set(1, 0, v, 1360, 768, &out) == KILN_ERR_INVALID_ARGUMENT);  // one texture, one view
    }
    {   // not drawn this time: asked again in the next frame, counted, and said
        Rig r;
        const auto h = make(r);
        CHECK(r.until(h, KILN_RENDER_VIEW_LIVE));
        r.book.may = KILN_RENDER_VIEWS_LIMIT;
        const unsigned draws = r.book.draws;
        const auto was = r.state(h).skipped;
        r.frame(30);
        CHECK(r.book.draws == draws && r.state(h).reason == KILN_RENDER_VIEWS_LIMIT && r.state(h).skipped - was >= 27);
        r.book.may = 0;
        r.frame(2);
        CHECK(r.book.draws > draws && r.state(h).reason == 0);
    }
}
void refused() {
    Rig r;
    KilnHandle h = 0;
    const auto no = [&](auto change) {
        auto v = view();
        change(v);
        return r.views.set(1, 0, v, 1360, 768, &h) == KILN_ERR_INVALID_ARGUMENT;
    };
    CHECK(no([](auto& v) { v.size = 8; }) && no([](auto& v) { v.flags = 16; }) && no([](auto& v) { v.texture = 0; }));
    CHECK(no([](auto& v) { v.fov = NAN; }) && no([](auto& v) { v.fov = 3.2f; }) && no([](auto& v) { v.rotation[3] = 0; }));
    CHECK(no([](auto& v) { v.position[1] = INFINITY; }) && no([](auto& v) { v.position[1] = 2e6; }) && no([](auto& v) { v.every = 601; }));
    CHECK(no([](auto& v) { v.shadow_maps = 7; }) && no([](auto& v) { v.shadow_size = 128; }) && no([](auto& v) { v.features = 1u << 20; }));
    CHECK(no([](auto& v) { v.features = KILN_RENDER_VIEW_FOG; }) && no([](auto& v) { v.detail[1] = 8; }) && no([](auto& v) { v.reserved = 1; }));
    CHECK(no([](auto& v) { v.near_plane = 5, v.far_plane = 4; }) && no([](auto& v) { v.scale = 1.5f; }) && no([](auto& v) { v.budget_ms = -1; }));
    CHECK(r.views.set(1, 0, view(), 128, 768, &h) == KILN_ERR_INVALID_ARGUMENT && r.views.set(0, 0, view(), 1360, 768, &h) == KILN_ERR_INVALID_ARGUMENT);
    CHECK(!r.views.counts().views && !r.book.links_in);
}

void lenses() {
    const auto project = [](const Shot& s, const double p[3], double out[2]) {
        // the game's straight matrix for this lens, then the tilt
        const float y = 1.f / std::tan(s.fov / 2);
        float m[16] = {y / s.aspect, 0, 0, 0, 0, y, 0, 0, 0, 0, -0.01f, 1, 0, 0, 0.1f, 0};
        CHECK(tilt(s, m) == s.tilted);
        krender::Camera c{};
        std::memcpy(c.pos, s.position, sizeof c.pos);
        std::memcpy(c.rot, s.rotation, sizeof c.rot);
        double e[3];
        krender::to_camera(c, p, e);
        const double w = m[3] * e[0] + m[7] * e[1] + m[11] * e[2] + m[15];
        CHECK(w > 0);
        out[0] = (m[0] * e[0] + m[4] * e[1] + m[8] * e[2]) / w;
        out[1] = (m[1] * e[0] + m[5] * e[1] + m[9] * e[2]) / w;
        // what the straight lens leaves out is not in the opening either
        CHECK(std::fabs(e[0] / e[2]) <= std::tan(s.fov / 2) * s.aspect + 1e-4 && std::fabs(e[1] / e[2]) <= std::tan(s.fov / 2) + 1e-4);
    };
    const double want[4][2] = {{-1, -1}, {1, -1}, {1, 1}, {-1, 1}};
    for (int turn = 0; turn != 12; ++turn)
        for (int from = 0; from != 5; ++from) {
            // a door of 1.2 x 2.4 m, turned and leaning, seen from several places before it
            const double a = turn * 0.6, lean = 0.2 * (turn % 3);
            const double right[3] = {std::cos(a), 0, std::sin(a)}, up[3] = {-std::sin(a) * std::sin(lean), std::cos(lean), std::cos(a) * std::sin(lean)};
            double ahead[3];
            lens::cross(right, up, ahead);
            KilnRenderView v = view();
            v.flags |= KILN_RENDER_VIEW_CORNERS;
            const double centre[3] = {100, 20, -300};
            for (int c = 0; c != 4; ++c)
                for (int i = 0; i != 3; ++i) v.corners[c][i] = centre[i] + right[i] * 0.6 * want[c][0] + up[i] * 1.2 * want[c][1];
            const double x = (from - 2) * 1.5, z = 0.5 + from;
            for (int i = 0; i != 3; ++i) v.position[i] = centre[i] + right[i] * x + up[i] * 0.4 - ahead[i] * z;
            KilnRenderView out;
            Shot s;
            CHECK(settle(v, 512, 1024, &out, &s) && s.tilted && std::fabs(s.aspect - 0.5f) < 1e-6);
            for (int c = 0; c != 4; ++c) {
                double at[2];
                project(s, v.corners[c], at);
                CHECK(std::fabs(at[0] - want[c][0]) < 1e-3 && std::fabs(at[1] - want[c][1]) < 1e-3);
            }
            for (int i = 0; i != 3; ++i) v.position[i] = centre[i] + ahead[i];  // from behind
            CHECK(!settle(v, 512, 1024, &out, &s));
            std::memcpy(v.corners[1], v.corners[0], sizeof v.corners[0]);       // no opening
            for (int i = 0; i != 3; ++i) v.position[i] = centre[i] - ahead[i];
            CHECK(!settle(v, 512, 1024, &out, &s));
        }
    Shot straight;
    KilnRenderView out;
    CHECK(settle(view(), 1360, 768, &out, &straight) && !straight.tilted && out.every == 3 && out.budget_ms == 1.5f && out.scale == 1);
    float m[16] = {1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 0, 1};
    CHECK(!tilt(straight, m) && m[0] == 1 && m[8] == 0);
}

void paces() {
    const auto cost = [](const Pace& p) { return 1.5f + 6.f * p.scale() * p.scale() * 1.044f; };  // PERF: fixed part and pixels
    {   // everything it may: it stays
        Pace p;
        p.ask(1360, 768, 1, 3, 3, false);
        for (int i = 0; i != 200; ++i) p.sample(cost(p), -1);
        CHECK(p.scale() == 1 && p.every() == 3);
    }
    {   // too dear: smaller, inside its share, and calm once it fits
        Pace p;
        p.ask(1360, 768, 1, 3, 1.5f, false);
        int changes = 0, late = 0;
        for (int i = 0; i != 600; ++i) changes += p.sample(cost(p), -1), late += i > 100 && p.sample(cost(p), -1);
        CHECK(p.scale() < 1 && p.scale() > 0.5f && p.every() == 3 && cost(p) <= 4.5f * 1.1f && changes < 8 && !late);
        CHECK(std::lround(p.scale() * 1360) % 64 == 0);
        p.ask(1360, 768, 1, 3, 6, false);  // a larger budget: it grows again by itself
        for (int i = 0; i != 600; ++i) p.sample(cost(p), -1);
        CHECK(p.scale() == 1);
    }
    {   // even the smallest is too dear: slower, odd steps only, then still
        Pace p;
        p.ask(1360, 768, 1, 2, 0.5f, false);
        std::set<uint32_t> steps;
        for (int i = 0; i != 400; ++i) p.sample(8, -1), steps.insert(p.every());
        CHECK((steps == std::set<uint32_t>{2, 5, 7, 9, 60}) && p.still());
        CHECK(p.scale() * p.scale() * 1360 * 768 >= 65536 * 0.99f);
        for (int i = 0; i != 2000; ++i) p.sample(0.2f, -1);
        CHECK(p.every() == 2 && p.scale() == 1);
    }
    {   // the screen sets the pace and 3 ms are left in each frame: no drawing longer than that
        Pace p;
        p.ask(1360, 768, 1, 3, 2.5f, false);
        for (int i = 0; i != 600; ++i) p.sample(cost(p), 3);
        CHECK(cost(p) <= 2.5f * 1.1f || p.scale() * 1360 * p.scale() * 768 < 70000);
    }
    {   // fixed, or not known: nothing changes by itself
        Pace p;
        p.ask(1360, 768, 0.5f, 1, 0.1f, true);
        for (int i = 0; i != 200; ++i) CHECK(!p.sample(20, -1));
        CHECK(p.scale() == 0.5f && p.every() == 1 && p.drawing_ms() > 19);
        p.ask(1360, 768, 1, 3, 0.1f, false);
        for (int i = 0; i != 200; ++i) CHECK(!p.sample(-1, 2));
        CHECK(p.scale() == 1 && p.drawing_ms() < 0);
    }
    // an even step with three shadow maps or more meets every one of them in time
    std::set<uint64_t> odd;
    uint64_t at = 0;
    for (uint64_t n = 0; n != 40; ++n) at += after(4, 3, n), odd.insert(at % 4);
    CHECK(odd.size() == 4 && after(4, 2, 3) == 4 && after(3, 6, 3) == 3 && after(1, 6, 3) == 1);
}
void terrain() {
    Settling s;
    s.begin(1000);
    Tree3 t{true, 2.f, 900, 1000};
    uint64_t now = 1000;
    for (; now < 4000; now += 16) t.factor -= 0.005f, s.tree(now, t), s.drew(now, true);
    CHECK(s.hold() && !s.ready());
    for (; now < 5600; now += 16) s.tree(now, t);
    CHECK(!s.hold() && !s.ready() && !s.timed_out());
    for (int i = 0; i != 10; ++i) s.drew(now += 50, true);
    CHECK(!s.ready());
    for (int i = 0; i != 14; ++i) s.drew(now += 50, true);
    CHECK(s.ready());
    s.begin(1000);  // never still, never whole: shown all the same, and it says so
    for (now = 1000; now < 200000 && !s.ready(); now += 48) t.factor = now / 48 % 2 ? 1.f : 2.f, s.tree(now, t), s.drew(now, false);
    CHECK(s.ready() && s.timed_out() && now > 100000 && now < 102000 && s.shows(now));
    s.begin(1000);  // an empty tree is not a still one
    t = {true, 1.f, 999, 1000};
    for (now = 1000; now < 20000; now += 16) s.tree(now, t);
    CHECK(s.hold());
}
}  // namespace

int main() {
    nobody();
    life();
    failures();
    ends();
    wishes();
    refused();
    lenses();
    paces();
    terrain();
    std::printf("second view: %u checks, %u failed\n", checks, failed);
    return failed != 0;
}
