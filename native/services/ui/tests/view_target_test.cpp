// SPDX-License-Identifier: MIT
// view_target_core.h over a fake game: a view's colour and depth come together, go back once each and never while the
// graphics card may still use them.
#include <cstdio>
#include <cstdlib>
#include <functional>
#include <map>
#include <string_view>
#include <utility>

#include "../view_target_core.h"

using namespace ktarget;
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
    uint64_t next_id = 10;
    std::map<uint64_t, std::pair<uint64_t, bool>> live;  // id -> graph, depth
    int made = 0, given_back = 0, wrong = 0, fail_at = 0;
    Call failure = Call::failed, release_answer = Call::ok;
    std::function<void()> during;
    Call allocate(uint64_t graph, uint32_t, uint32_t, bool depth, Ref* out) override {
        if (during) std::exchange(during, {})();
        if (++made == fail_at) return failure;
        *out = {graph, ++next_id};
        live[out->id] = {graph, depth};
        return Call::ok;
    }
    Call release(uint64_t graph, Ref* ref) override {
        ++given_back;
        if (release_answer != Call::ok) return release_answer;
        const auto it = live.find(ref->id);
        if (it == live.end() || it->second.first != graph) ++wrong;
        else live.erase(it);
        return Call::ok;
    }
};
constexpr uint64_t G = 0x1000, G2 = 0x2000;
constexpr KilnOwner A = 7, B = 8;
struct Rig {
    Game game;
    Core core{game};
    uint64_t frame = 100;
    void step(uint64_t graph = G, uint64_t behind = 2) { ++frame; core.pump(graph, frame, frame - behind); }
    bool use(uint64_t id, Target* t, const char** why = nullptr, uint64_t graph = G) { return core.use(id, graph, frame, t, why); }
};
}  // namespace

int main() {
    {  // A retry on the old clock must not block the new device.
        Rig r;
        r.game.fail_at = 1;
        const auto id = r.core.keep(A, 16, 16);
        r.core.pump(G, 10000, 9998);
        r.core.close(G);
        r.core.pump(G2, 1, 0);
        Target t;
        CHECK(r.core.use(id, G2, 1, &t, nullptr) && t.color.graph == G2 && t.depth.graph == G2);
    }
    {  // no consumer: nothing is made, whatever the frame does
        Rig r;
        for (int i = 0; i < 50; ++i) r.step();
        r.core.close(G);
        r.core.invalidate();
        CHECK(!r.core.busy() && !r.game.made && !r.game.given_back);
        CHECK(!r.core.keep(0, 4, 4) && !r.core.keep(A, 0, 4) && !r.core.keep(A, 4, 0) && !r.core.busy());
    }
    {  // both images at the next pump, the same ones every frame, back once after the last frame that named them
        Rig r;
        const auto id = r.core.keep(A, 640, 360);
        Target t;
        const char* why = nullptr;
        CHECK(id && !r.use(id, &t, &why) && why && !r.game.made);
        r.step();
        CHECK(r.use(id, &t) && t.color && t.depth && t.color != t.depth && t.width == 640 && t.height == 360);
        CHECK(!r.game.live.at(t.color.id).second && r.game.live.at(t.depth.id).second);
        Target again;
        for (int i = 0; i < 20; ++i) r.step(), CHECK(r.use(id, &again) && again.color == t.color && again.depth == t.depth);
        CHECK(r.game.made == 2 && !r.game.given_back);
        CHECK(r.core.drop(id) && !r.core.drop(id) && !r.use(id, &t, &why));
        r.step();
        CHECK(!r.game.given_back && r.core.counts().dying == 2 && r.core.busy());
        r.step();
        CHECK(r.game.given_back == 2 && !r.game.wrong && r.game.live.empty() && !r.core.busy());
        r.step();
        CHECK(r.game.given_back == 2);
    }
    {  // the depth cannot be made: the colour goes back at once, and a later try makes both
        Rig r;
        r.game.fail_at = 2;
        const auto id = r.core.keep(A, 64, 64);
        r.step();
        Target t;
        const char* why = nullptr;
        CHECK(!r.use(id, &t, &why) && std::string_view(why).find("tries again") != std::string_view::npos);
        CHECK(r.game.made == 2 && r.game.given_back == 1 && r.game.live.empty());
        for (uint64_t i = 1; i < kpicture::kAllocateAgain; ++i) r.step();
        CHECK(r.game.made == 2);
        r.step();
        CHECK(r.use(id, &t) && r.game.made == 4 && r.game.live.size() == 2);
        // the colour cannot be made: no depth is asked for
        r.game.fail_at = 5;
        const auto other = r.core.keep(B, 64, 64);
        r.step();
        CHECK(r.game.made == 5 && !r.use(other, &t) && r.use(id, &t));
    }
    {  // two mods, one leaves
        Rig r;
        const auto a = r.core.keep(A, 64, 64), b = r.core.keep(B, 32, 32);
        r.step();
        Target ta, tb;
        CHECK(r.use(a, &ta) && r.use(b, &tb) && ta.color != tb.color && tb.width == 32);
        r.core.retire(A);
        CHECK(!r.core.keep(A, 64, 64));  // a mod that has gone gets no other one
        CHECK(!r.use(a, &ta) && r.use(b, &tb));
        r.step(G, 0);
        r.step(G, 0);
        CHECK(r.game.given_back == 2 && r.game.live.count(tb.color.id) && r.game.live.count(tb.depth.id) && !r.game.wrong);
    }
    {  // dropped while the game makes them: neither is lost
        Rig r;
        const auto id = r.core.keep(A, 64, 64);
        r.game.during = [&] { CHECK(r.core.drop(id)); };
        r.step();
        CHECK(r.game.made == 2 && r.game.live.size() == 2 && r.core.busy());
        r.step();
        CHECK(r.game.given_back == 2 && r.game.live.empty() && !r.core.busy());
    }
    {  // another world: new images, the old ones only once the card is past them
        Rig r;
        const auto id = r.core.keep(A, 64, 64);
        r.step();
        Target t, u;
        CHECK(r.use(id, &t));
        r.core.invalidate();
        CHECK(!r.use(id, &u));
        r.step();
        CHECK(r.use(id, &u) && u.color != t.color && r.game.live.size() == 4);
        r.step();
        CHECK(r.game.live.size() == 2 && !r.game.wrong);
        // another graph takes the pump: the old one's images wait for its own close
        CHECK(!r.use(id, &t, nullptr, G2));
        r.step(G2);
        CHECK(r.use(id, &t, nullptr, G2) && t.color.graph == G2 && r.core.counts().dying == 2);
        for (int i = 0; i < 5; ++i) r.step(G2);
        CHECK(r.game.live.size() == 4);
        r.core.close(G);
        CHECK(r.game.live.size() == 2 && !r.game.wrong && r.use(id, &t, nullptr, G2));
        r.core.close(G2);
        CHECK(r.game.live.empty() && !r.game.wrong && r.game.made == r.game.given_back && !r.use(id, &t, nullptr, G2));
        CHECK(r.core.drop(id) && !r.core.busy());
    }
    {  // a fault: off for the session, no further call
        Rig r;
        r.game.fail_at = 2;
        r.game.failure = Call::faulted;
        const auto id = r.core.keep(A, 64, 64);
        r.step();
        Target t;
        const char* why = nullptr;
        CHECK(r.core.off() && !r.core.busy() && !r.use(id, &t, &why) && *why && !r.core.keep(A, 64, 64) && !r.game.given_back);
        Rig q;
        const auto two = q.core.keep(A, 64, 64);
        q.step();
        CHECK(q.use(two, &t) && q.core.drop(two));
        q.game.release_answer = Call::faulted;
        q.step(), q.step(), q.step();
        CHECK(q.core.off() && q.game.given_back == 1);
    }
    std::printf("view targets: %d checks passed\n", checks);
}
