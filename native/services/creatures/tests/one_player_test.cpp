// SPDX-License-Identifier: MIT
// Everything that writes into one player's ClientAnimationGraphInput before client_update_animation_graph_2 evaluates the graph, on the same
// bytes and in the game's order: what the server sent, the game's copy of it for this picture, kiln.playeranim's stage after that copy (the time
// of a pose on the server's clock, numbers.cpp), then this service's stage right before the graph (the numbers mods show, anim_screen.cpp).
// kiln.combat's action speed has a stage before the same program too: it only notes for its thread which program runs, and touches no component
// (action_speed.cpp, stage_before).
#define main anim_screen_main
#include "anim_screen_test.cpp"
#undef main

#include "../../playeranim/numbers.h"

namespace {
namespace pose = kpa::numbers;

constexpr KilnEntity kPlayer = 1;
constexpr uint32_t kHit = 0x232a4502u, kSide = 0x51de0001u, kAhead = 0x51de0002u, kStart = 0x57a70001u, kProgress = 0x57a70002u;
constexpr int64_t kSecond = 1'000'000'000, kPicture = 6'944'444;  // 144 pictures a second

void test_all_of_them_on_one_player(int64_t up) {
    fresh();
    g.refills = false;  // filled by hand below: the pose's stage comes between the game's copy and ours
    pose::Layout l;
    l.place_size = 8;
    l.place_count = kPlaces;
    l.place_value = 4;
    pose::Ids ids;
    ids.own = {kSide, kAhead, kStart, kProgress};
    ids.timed = {{kStart, kProgress}};
    ids.filter = uint64_t{1} << (kStart & 63);

    Entity& player = g.ents[kPlayer];
    const int64_t begin = up + 250 * 1'000'000;
    int64_t at = up;
    const auto picture = [&] {
        at += kPicture;
        player.fill();
        pose::count_up(player.comp + kOffNumbers, l, ids, at);
        frame({kPlayer});
    };
    // hit while a pose with two numbers and a start plays, which begins in a quarter of a second
    player.server = {{kHit, 90.0f}, {kSide, 0.5f}, {kAhead, -0.25f}, {kStart, pose::travel(begin, up)}};
    picture();
    CHECK(player.numbers().size() == 4 && player.number(kProgress) == 0);
    CHECK(show(kModA, kPlayer, kTurn, 1.0f) == KILN_OK);    // a number of another mod's, for this screen alone
    CHECK(show(kModB, kPlayer, kAhead, 0.75f) == KILN_OK);  // and one over the pose's own
    float last = 0;
    int moved = 0;
    for (int i = 0; i < 300; ++i) {
        picture();
        const float seconds = player.number(kProgress);
        CHECK(std::fabs(seconds - std::max(0.0, static_cast<double>(at - begin) / kSecond)) < 0.0011);
        if (last > 0) CHECK(std::fabs(seconds - last - static_cast<double>(kPicture) / kSecond) < 1e-5);  // every picture the same way on
        moved += seconds > last;
        last = seconds;
        CHECK(player.number(kStart) == -999);  // the graph reads the seconds; the start is only what travels
        CHECK(player.number(kHit) == 90.0f && player.number(kSide) == 0.5f);
        CHECK(player.number(kAhead) == 0.75f && player.number(kTurn) == 1.0f);
        CHECK(player.numbers().size() == 5);
        if (i > 1) CHECK(screen(kPlayer, kProgress).rc == KILN_OK && screen(kPlayer, kProgress).g.value == seconds);  // and a mod reads what is drawn
    }
    CHECK(moved > 260);
    // what was shown goes: the pose's own numbers are there as the server has them, and the time goes on
    CHECK(graph_input_hide_api(kModA, kPlayer, 0) == KILN_OK && graph_input_hide_api(kModB, kPlayer, 0) == KILN_OK);
    picture();
    CHECK(player.number(kAhead) == -0.25f && player.numbers().size() == 4 && player.number(kProgress) > last);
    // the pose ends: nothing of it stays behind
    player.server = {{kHit, 90.0f}};
    picture();
    CHECK(player.numbers().size() == 1);
    // the places are full: a shown number finds none, and the pose keeps its time
    player.server.clear();
    for (uint32_t i = 0; i < kPlaces - 1; ++i) player.server.emplace_back(0x7000 + i, 1.0f);
    player.server.emplace_back(kStart, pose::travel(begin, up));
    CHECK(show(kModA, kPlayer, kTurn, 1.0f) == KILN_OK);
    picture();
    CHECK(player.number(kProgress) > last && player.number(kTurn) == -999 && player.numbers().size() == kPlaces);
}
}  // namespace

int main() {
    test_all_of_them_on_one_player(3600 * kSecond);
    test_all_of_them_on_one_player(90 * 86400 * kSecond);
    std::printf("one player, every stage before its graph: %d checks, %d failed\n", checks, failures);
    return failures ? 1 : 0;
}
