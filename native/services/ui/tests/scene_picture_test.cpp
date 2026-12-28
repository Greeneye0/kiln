// SPDX-License-Identifier: MIT
// scene_picture_core.h over a fake game: when an image is made, written, shown and given back, and what a reader is
// told about it. Every rule has a case where it holds and one where the game does something else.
#include <cstdlib>
#include <functional>
#include <map>
#include <set>
#include <string>
#include <utility>

#include "../scene_picture_core.h"

using namespace kpicture;
namespace {
int checks = 0;
void need(bool ok, const char* text, int line) {
    ++checks;
    if (ok) return;
    std::fprintf(stderr, "FAIL line %d: %s\n", line, text);
    std::exit(1);
}
#define CHECK(x) need((x), #x, __LINE__)

struct Game final : Engine {
    uint64_t next_id = 100;
    std::map<uint64_t, uint64_t> live;  // id -> graph
    int allocations = 0, releases = 0, double_free = 0;
    Call answer = Call::ok;
    Call release_answer = Call::ok;
    std::function<void()> during;
    Call allocate(uint64_t graph, uint32_t, uint32_t, bool, Ref* out) override {
        ++allocations;
        if (during) std::exchange(during, {})();
        if (answer != Call::ok) return answer;
        *out = {graph, ++next_id};
        live[out->id] = graph;
        return Call::ok;
    }
    Call release(uint64_t graph, Ref* ref) override {
        ++releases;
        if (release_answer != Call::ok) return release_answer;
        auto it = live.find(ref->id);
        if (it == live.end() || it->second != graph) ++double_free;
        else live.erase(it);
        return Call::ok;
    }
};
constexpr uint64_t G = 0x1000, G2 = 0x2000;
constexpr KilnOwner A = 7, B = 8;

Description pass(uint64_t frame, uint64_t view = 0, uint32_t w = 1280, uint32_t h = 720, bool depth = false) {
    Description d;
    d.frame = frame;
    d.view = view;
    d.session = 3;
    d.width = w;
    d.height = h;
    d.exposure = 0.5f;
    d.depth = depth;
    return d;
}
Camera camera(float mark) {
    Camera c;
    for (int i = 0; i < 4; ++i) c.view[i * 5] = c.projection[i * 5] = 1;
    c.view[12] = mark;
    return c;
}
struct Rig {
    Game game;
    Core core{game};
    // One game frame: the pump, a picture for `texture`, its command and the end of the view's call.
    uint64_t draw(KilnHandle texture, uint64_t frame, uint64_t completed, uint64_t view = 0) {
        core.pump(G, frame, completed);
        Write w;
        if (!core.begin(texture, G, pass(frame, view), &w)) return 0;
        core.executed(w.serial);
        core.pose(view, frame, camera(float(frame)));
        return w.serial;
    }
};

void nobody() {
    Rig r;
    CHECK(!r.core.busy() && !r.core.leased() && !r.core.unposed());
    for (uint64_t f = 1; f < 50; ++f) CHECK(!r.draw(1, f, f));
    Shown s;
    const char* why = nullptr;
    CHECK(!r.core.sample(1, G, 4, &s, &why) && why);
    CHECK(!r.core.expects(1));
    CHECK(!r.game.allocations && !r.game.releases);
    // Used and given back: the same silence as before the first use.
    const auto l = r.core.bind(A, 1, 1280, 720, true);
    CHECK(l && r.core.busy() && r.core.leased());
    for (uint64_t f = 50; f < 60; ++f) CHECK(r.draw(1, f, f - 2));
    CHECK(r.game.live.size() == 6);  // newest finished pair and two writes
    CHECK(r.core.unbind(l) && !r.core.unbind(l));
    CHECK(!r.core.leased() && r.core.busy() && !r.core.unposed());
    r.core.pump(G, 60, 58);
    CHECK(r.game.live.size() == 6);  // the GPU is still at the last frame that wrote them
    r.core.pump(G, 61, 59);
    CHECK(r.game.live.empty() && !r.core.busy() && !r.game.double_free);
    const int a = r.game.allocations, b = r.game.releases;
    for (uint64_t f = 61; f < 90; ++f) CHECK(!r.draw(1, f, f));
    CHECK(r.game.allocations == a && r.game.releases == b);
}

void first_picture_waits() {
    Rig r;
    const auto l = r.core.bind(A, 1, 1280, 720, false);
    Shown s;
    Description d;
    const char* why = nullptr;
    CHECK(!r.core.latest(l, &d, &why) && std::string(why).find("room") != std::string::npos);
    r.core.pump(G, 10, 8);
    CHECK(r.game.allocations == 1);
    CHECK(!r.core.sample(l, G, 10, &s, &why));
    Write w;
    CHECK(r.core.begin(1, G, pass(10), &w));
    // Declared, not run: never shown, whatever the GPU says.
    CHECK(!r.core.sample(l, G, 10, &s, &why));
    r.core.pump(G, 11, 10);
    CHECK(!r.core.sample(l, G, 11, &s, &why) && r.core.counts().made == 0);
    CHECK(r.core.begin(1, G, pass(11), &w));
    r.core.executed(w.serial);
    r.core.pose(0, 11, camera(11));
    CHECK(!r.core.sample(l, G, 11, &s, &why) && std::string(why) == kNoPicture);
    r.core.pump(G, 12, 10);
    CHECK(!r.core.sample(l, G, 12, &s, &why));
    r.core.pump(G, 13, 11);
    CHECK(r.core.sample(l, G, 13, &s, &why));
    CHECK(s.picture.frame == 11 && s.picture.posed && s.picture.camera.view[12] == 11 && s.picture.exposure == 0.5f);
    CHECK(s.width == 1280 && s.picture.width == 1280 && !s.depth && s.color.graph == G);
    CHECK(r.core.latest(l, &d, &why) && d.serial == s.picture.serial);
}

void publication() {
    Rig r;
    const auto l = r.core.bind(A, 1, 640, 360, true);
    r.core.pump(G, 9, 7);
    r.core.pump(G, 10, 8);
    Write first, pending;
    CHECK(r.core.begin(1, G, pass(10, 0, 640, 360, true), &first));
    r.core.executed(first.serial);
    r.core.pose(0, 10, camera(10));
    r.core.pump(G, 11, 9);
    r.core.pump(G, 12, 10);
    CHECK(r.core.begin(1, G, pass(12, 0, 256, 256, true), &pending));
    Description d;
    Shown s;
    CHECK(r.core.latest(l, &d, nullptr) && d.frame == 10 && d.camera.view[12] == 10);
    CHECK(r.core.sample(l, G, 12, &s, nullptr) && s.picture.serial == d.serial && s.picture.width == 640);
    CHECK(s.color == first.color && s.depth == first.depth && s.color != pending.color && s.depth != pending.depth);
    // An abandoned pass may never have reached the executor.
    r.core.pump(G, 14, 12);
    CHECK(r.core.latest(l, &d, nullptr) && d.frame == 10);
    CHECK(r.core.begin(1, G, pass(14, 0, 256, 256, true), &pending));
    r.core.executed(pending.serial);
    r.core.pose(0, 14, camera(14));
    r.core.pump(G, 15, 13);
    CHECK(r.core.latest(l, &d, nullptr) && d.frame == 10);
    r.core.pump(G, 16, 14);
    CHECK(r.core.sample(l, G, 16, &s, nullptr) && s.picture.serial == pending.serial &&
          s.color == pending.color && s.depth == pending.depth && s.picture.camera.view[12] == 14);
    r.core.close(G);
    r.core.pump(G2, 1, 0);
    CHECK(r.core.begin(1, G2, pass(1), &first));
    r.core.drop(1);
    r.core.pump(G2, 3, 1);
    CHECK(!r.core.busy() && r.game.live.empty() && !r.game.double_free);
}

void newest_one_only() {
    Rig r;
    const auto l = r.core.bind(A, 1, 1280, 720, false);
    r.draw(1, 10, 7);
    r.draw(1, 11, 10);
    Shown s;
    // Two copies wait for the GPU. A draw samples the newest finished one.
    CHECK(r.draw(1, 12, 10));
    CHECK(r.core.sample(l, G, 12, &s, nullptr) && s.picture.frame == 10);
    // The picture rests for many frames: it stays, with its own camera and frame, and nothing is copied or made.
    const int a = r.game.allocations;
    for (uint64_t f = 13; f < 40; ++f) {
        r.core.pump(G, f, f - 2);
        const auto expected = std::min<uint64_t>(f - 2, 12);
        CHECK(r.core.sample(l, G, f, &s, nullptr) && s.picture.frame == expected && s.picture.camera.view[12] == float(expected));
    }
    CHECK(r.game.allocations == a && r.core.counts().made == 1);
    // An abandoned copy leaves the one before it.
    Write w;
    CHECK(r.core.begin(1, G, pass(40), &w));
    r.core.abandon(w.serial);
    CHECK(r.core.sample(l, G, 40, &s, nullptr) && s.picture.frame == 12);
    // A command the game threw away (a failed submit): once the GPU is past that frame it never was.
    CHECK(r.core.begin(1, G, pass(41), &w));
    r.core.pump(G, 44, 41);
    CHECK(r.core.sample(l, G, 44, &s, nullptr) && s.picture.frame == 12);
    r.core.executed(w.serial);  // late: nothing to mark any more
    CHECK(r.core.counts().made == 1);
}

void views_apart() {
    for (int second_first = 0; second_first < 2; ++second_first) {
        Rig r;
        const auto own = r.core.bind(A, 1, 1280, 720, false), other = r.core.bind(A, 2, 512, 256, true);
        r.core.pump(G, 10, 8);
        r.core.pump(G, 10, 8);  // the depth image comes after its colour
        Write a, b;
        auto one = [&] { CHECK(r.core.begin(1, G, pass(10), &a)); };
        auto two = [&] { CHECK(r.core.begin(2, G, pass(10, 5, 640, 360, true), &b)); };
        if (second_first) two(), one();
        else one(), two();
        CHECK(a.color.id != b.color.id && !a.depth && b.depth && b.depth.id != b.color.id);
        CHECK(a.width == 1280 && a.height == 720 && b.width == 512 && b.height == 256);
        r.core.executed(a.serial);
        r.core.executed(b.serial);
        // Each camera reaches only its own view's picture, in either order.
        r.core.pose(second_first ? 0 : 5, 10, camera(second_first ? 1 : 2));
        CHECK(r.core.unposed());
        r.core.pose(second_first ? 5 : 0, 10, camera(second_first ? 2 : 1));
        CHECK(!r.core.unposed());
        r.core.pump(G, 12, 10);
        Shown s;
        CHECK(r.core.sample(own, G, 12, &s, nullptr) && s.picture.view == 0 && s.picture.camera.view[12] == 1);
        CHECK(r.core.sample(other, G, 12, &s, nullptr) && s.picture.view == 5 && s.picture.camera.view[12] == 2 && s.depth);
        r.core.pose(5, 10, camera(9));  // again: the first one stands
        CHECK(r.core.sample(other, G, 12, &s, nullptr) && s.picture.camera.view[12] == 2);
    }
    // A camera with a hole is none.
    Rig r;
    const auto l = r.core.bind(A, 1, 64, 64, false);
    r.core.pump(G, 10, 8);
    Write w;
    CHECK(r.core.begin(1, G, pass(10), &w));
    r.core.executed(w.serial);
    Camera bad = camera(1);
    bad.view[3] = NAN;
    r.core.pose(0, 10, bad);
    r.core.pump(G, 11, 10);
    Shown s;
    CHECK(r.core.sample(l, G, 11, &s, nullptr) && !s.picture.posed);
}

void sizes() {
    uint32_t w = 0, h = 0;
    const float all[4]{0, 0, 1, 1}, middle[4]{0.25f, 0.25f, 0.75f, 0.75f}, none[4]{0.5f, 0, 0.5f, 1}, bad[4]{0, NAN, 1, 1};
    CHECK(used_size(all, 1920, 1080, 1024, 1024, &w, &h) && w == 1024 && h == 1024);
    CHECK(used_size(all, 256, 256, 1024, 1024, &w, &h) && w == 256 && h == 256);
    CHECK(used_size(middle, 1920, 1080, 1024, 1024, &w, &h) && w == 960 && h == 540);
    CHECK(!used_size(none, 1920, 1080, 64, 64, &w, &h) && !used_size(bad, 1920, 1080, 64, 64, &w, &h));
    CHECK(!used_size(all, 0, 1080, 64, 64, &w, &h));
    // Size changes reuse the published and writing slots.
    Rig r;
    const auto l = r.core.bind(A, 1, 1024, 1024, false);
    r.core.pump(G, 1, 0);
    uint64_t frame = 2;
    for (uint32_t side : {1024u, 256u, 512u, 256u, 2048u}) {
        Write out;
        CHECK(r.core.begin(1, G, pass(frame, 0, side, side), &out) && out.width == std::min(side, 1024u));
        r.core.executed(out.serial);
        ++frame;
        r.core.pump(G, frame, frame - 1);
        Shown s;
        CHECK(r.core.sample(l, G, frame, &s, nullptr) && s.picture.width == std::min(side, 1024u) && s.width == 1024);
    }
    CHECK(r.game.allocations == 2);
}

void owners() {
    Rig r;
    const auto a = r.core.bind(A, 1, 64, 64, false), a2 = r.core.bind(A, 1, 64, 64, true), b = r.core.bind(B, 2, 64, 64, false);
    for (uint64_t f = 10; f < 14; ++f) {
        r.core.pump(G, f, f - 1);
        for (KilnHandle texture : {1, 2}) {
            Write w;
            CHECK(r.core.begin(texture, G, pass(f), &w));
            r.core.executed(w.serial);
        }
    }
    CHECK(r.game.live.size() == 6);  // both leases share the same two slots
    CHECK(!r.core.bind(B, 1, 64, 64, false));
    CHECK(r.core.unbind(a));
    Shown s;
    CHECK(r.core.sample(a2, G, 14, &s, nullptr));
    r.core.retire(A);
    const char* why = nullptr;
    CHECK(!r.core.sample(a2, G, 14, &s, &why) && std::string(why) == "The texture has ended.");
    CHECK(r.core.sample(b, G, 14, &s, nullptr));  // the other mod's stays
    CHECK(!r.core.bind(A, 3, 64, 64, false));     // a mod that has gone gets nothing new
    CHECK(!r.core.unbind(a2));
    r.core.pump(G, 15, 13);
    CHECK(r.game.live.size() == 6);  // sampled in frame 14
    r.core.pump(G, 16, 14);
    CHECK(r.game.live.size() == 2);
    // The texture ends while its copy is recorded and not yet run.
    Write w;
    CHECK(r.core.begin(2, G, pass(16), &w));
    r.core.drop(2);
    r.core.executed(w.serial);
    r.core.pose(0, 16, camera(1));
    CHECK(!r.core.leased() && !r.core.expects(2));
    r.core.pump(G, 17, 15);
    CHECK(r.game.live.size() == 2);
    r.core.pump(G, 18, 16);
    CHECK(r.game.live.empty() && !r.core.busy() && !r.game.double_free);
}

void world_and_device() {
    Rig r;
    const auto l = r.core.bind(A, 1, 64, 64, true);
    for (uint64_t f = 10; f < 14; ++f) r.draw(1, f, f - 1);
    r.core.invalidate();  // another world: the lease waits for a new picture, the old one is never shown
    Shown s;
    const char* why = nullptr;
    CHECK(!r.core.sample(l, G, 14, &s, &why) && r.core.leased());
    CHECK(r.draw(1, 14, 13) && r.game.live.size() == 2);  // the old slots went back, a new pair came
    r.draw(1, 15, 14);
    CHECK(r.core.sample(l, G, 15, &s, nullptr) && s.picture.frame == 14);
    // The game closes its graph: everything of it goes back there and then, nothing afterwards.
    r.core.close(G);
    CHECK(r.game.live.empty() && !r.game.double_free);
    r.core.close(G);
    CHECK(!r.core.sample(l, G, 15, &s, &why));
    const int releases = r.game.releases;
    r.core.pump(G2, 1, 0);
    Write w;
    CHECK(!r.core.begin(1, G, pass(1), &w));  // the old device's pass
    CHECK(r.core.begin(1, G2, pass(1), &w) && w.color.graph == G2);
    CHECK(r.game.releases == releases);
    r.core.executed(w.serial);
    r.core.pump(G2, 2, 1);
    CHECK(!r.core.sample(l, G, 2, &s, &why) && std::string(why) == "The graphics device changed.");
    CHECK(r.core.sample(l, G2, 2, &s, nullptr));
}

void failures() {
    {
        Rig r;
        r.game.answer = Call::failed;
        const auto l = r.core.bind(A, 1, 64, 64, false);
        CHECK(r.core.expects(1));
        for (uint64_t f = 1; f <= kAllocateAgain; ++f) r.core.pump(G, f, 0);
        CHECK(r.game.allocations == 1 && !r.core.expects(1));  // one try a second, and nobody waits for it
        const char* why = nullptr;
        Description d;
        CHECK(!r.core.latest(l, &d, &why) && std::string(why).find("could not") != std::string::npos);
        r.game.answer = Call::ok;
        r.core.pump(G, 1 + kAllocateAgain, 0);
        CHECK(r.game.allocations == 2 && r.core.expects(1));
    }
    {
        Rig r;  // released while the game made the image, and bound again with another size
        auto l = r.core.bind(A, 1, 64, 64, false);
        r.game.during = [&] { r.core.unbind(l), l = r.core.bind(A, 1, 128, 128, false); };
        r.core.pump(G, 1, 0);
        CHECK(r.game.live.size() == 1);
        r.core.pump(G, 2, 0);  // the orphan goes back, the new size comes
        CHECK(r.game.live.size() == 1 && r.game.allocations == 2 && !r.game.double_free);
        Write w;
        CHECK(r.core.begin(1, G, pass(2), &w) && w.width == 128);
    }
    for (int in_release = 0; in_release < 2; ++in_release) {
        Rig r;
        const auto l = r.core.bind(A, 1, 64, 64, false);
        if (in_release) {
            r.core.pump(G, 1, 0);
            r.game.release_answer = Call::faulted;
            r.core.unbind(l);
        } else r.game.answer = Call::faulted;
        r.core.pump(G, 2, 1);
        CHECK(r.core.off() && !r.core.busy() && !r.core.leased());
        const int calls = r.game.allocations + r.game.releases;
        CHECK(!r.core.bind(A, 2, 64, 64, false));
        r.core.pump(G, 3, 2);
        r.core.close(G);
        CHECK(r.game.allocations + r.game.releases == calls);  // no call after a fault
    }
}
}  // namespace

int main() {
    publication();
    nobody();
    first_picture_waits();
    newest_one_only();
    views_apart();
    sizes();
    owners();
    world_and_device();
    failures();
    std::printf("kept pictures: %d checks passed\n", checks);
}
