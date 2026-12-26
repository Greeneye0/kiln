// SPDX-License-Identifier: MIT
#include "../player_input_history.h"

#include <cassert>
#include <limits>

using namespace kiln::playerstate;
constexpr uint32_t Jump = KILN_PLAYER_INPUT_JUMP;
constexpr uint32_t Sprint = KILN_PLAYER_INPUT_SPRINT;
constexpr uint32_t Move = KILN_PLAYER_INPUT_MOVE;
constexpr uint32_t Look = KILN_PLAYER_INPUT_LOOK;
constexpr uint32_t Fresh = KILN_PLAYER_INPUT_FRESH;
constexpr uint32_t Stale = KILN_PLAYER_INPUT_STALE;
constexpr uint32_t Replicated = KILN_PLAYER_INPUT_REPLICATED;
constexpr uint32_t Synthetic = KILN_PLAYER_INPUT_SYNTHETIC;

int main() {
    const KilnPlayerInputSession a{1, 1, 1, 64, 128, 0}, b{1, 1, 2, 65, 129, 0};
    const KilnPlayerInputSession replacement{1, 42, 1, 64, 130, 0}, other_world{2, 1, 1, 64, 128, 0};
    const KilnPlayerInputSession different_peer{1, 1, 1, 64, 130, 0}, different_join{1, 42, 1, 64, 128, 0};
    InputHistory history;
    InputValues a_values{Move | Look | Jump | Sprint, Jump | Sprint, {3.0f, 4.0f}, {0, 0, 0, 2}};
    InputValues b_values{Move | Jump, 0, {-0.5f, 0.0f}, {}};
    history.observe(a, Synthetic, 1, 100, 100, a_values);
    history.observe(b, Synthetic, 1, 100, 100, b_values);
    auto sample = history.read(a, 2, 130);  // a loaded server may advance many game-clock ticks between consecutive steps
    assert(sample.status == Fresh && sample.source == Synthetic && sample.sample_step == 1 && sample.read_step == 2);
    assert(sample.fields == a_values.fields && sample.held == 0 && sample.pressed == 0);
    assert(sample.move[0] == 0.6f && sample.move[1] == 0.8f && sample.look[2] == 1.0f);
    assert(history.read(b, 2, 102).move[0] == -0.5f);
    assert(history.read(replacement, 2, 102).status == Stale);
    assert(history.read(other_world, 2, 102).status == Stale);
    assert(history.read(different_peer, 2, 102).status == Stale);
    assert(history.read(different_join, 2, 102).status == Stale);

    a_values.held = 0;
    history.observe(a, Synthetic, 2, 102, 102, a_values);
    assert(history.read(a, 3, 104).released == 0);
    a_values.held = Jump | Sprint;
    history.observe(a, Synthetic, 3, 104, 104, a_values);
    sample = history.read(a, 4, 105);
    assert(sample.held == (Jump | Sprint) && sample.pressed == (Jump | Sprint));
    assert(history.read(a, 4, 105).pressed == sample.pressed);
    assert(history.read(a, 5, 106).pressed == 0);
    assert(history.read(b, 4, 105).held == 0);
    history.observe(a, Synthetic, 4, 106, 106, a_values);
    assert(history.read(a, 5, 106).pressed == 0);
    a_values.held = Sprint;
    history.observe(a, Synthetic, 5, 108, 108, a_values);
    assert(history.read(a, 6, 110).released == Jump);
    auto stale = history.read(a, 7, 110);  // two simulation steps with no synthetic producer, regardless of the game clock
    assert(stale.status == Stale && stale.sample_step == 5 && stale.fields == 0 && stale.held == 0 && stale.released == 0);
    history.observe(a, Synthetic, 21, 130, 130, a_values);
    assert(history.read(a, 22, 131).held == 0);

    a_values.held = 0;
    history.observe(a, Replicated, 24, 140, 139, a_values);
    assert(history.movement_clock(1, 64, 24, 140) == 139);  // that input, even when it arrived late
    assert(history.movement_clock(1, 64, 25, 141) == 141);  // the next (held-input) step has its own clock
    assert(history.movement_clock(1, 128, 24, 140) == 140); // slot reused
    assert(history.read(a, 25, 141).held == 0);
    a_values.held = Jump;
    history.observe(a, Replicated, 25, 142, 140, a_values);
    sample = history.read(a, 26, 143);
    assert(sample.status == Fresh && sample.source == Replicated && sample.pressed == Jump);
    a_values.held = Sprint;
    history.observe(a, Replicated, 26, 144, 139, a_values);  // old packet received after a newer one
    history.observe(a, Replicated, 26, 144, 140, a_values);  // duplicate
    history.observe(a, Replicated, 26, 144, 145, a_values);  // future
    history.observe(a, Replicated, 40, 170, 145, a_values);  // too old to refresh
    assert(history.read(a, 27, 145).sample_step == 25);
    assert(history.read(a, 41, 171).status == Stale);
    history.observe(replacement, Replicated, 42, 172, 172, a_values);
    assert(history.read(replacement, 43, 173).held == 0 && history.read(a, 43, 173).status == Stale);
    assert(history.read(other_world, 43, 173).status == Stale);

    a_values.fields = Move | Look | Jump;
    a_values.move[0] = std::numeric_limits<float>::infinity();
    a_values.rotation[3] = 0;
    history.observe(replacement, Replicated, 43, 174, 174, a_values);
    sample = history.read(replacement, 44, 175);
    assert(sample.status == Fresh && sample.fields == Jump && sample.move[0] == 0 && sample.look[2] == 0);
    a_values.fields = 0;
    history.observe(replacement, Replicated, 44, 176, 176, a_values);
    assert(history.read(replacement, 45, 177).status == KILN_PLAYER_INPUT_UNAVAILABLE);

    InputHistory wrap;
    a_values = {Jump, 0, {}, {}};
    wrap.observe(a, Replicated, 1, 0xFFFFFFFFu, 0xFFFFFFFFu, a_values);
    a_values.held = Jump;
    wrap.observe(a, Replicated, 2, 0, 0, a_values);
    assert(wrap.read(a, 3, 1).pressed == Jump);
    wrap.clear();
    assert(wrap.read(a, 3, 1).status == Stale);
}
