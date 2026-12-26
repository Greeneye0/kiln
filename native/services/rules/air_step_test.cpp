// SPDX-License-Identifier: MIT
// Drive the game's generated calls from the same callback that Kiln.Rules uses inside the movement job.
#define KILN_RULES_HOST_TEST
#include "rules.cpp"
#include "fake_gf.h"
#include "game_functions/combat.g.h"
#include "game_functions/gameplay.g.h"
#include "game_functions/rules.g.h"

#include <cassert>

namespace {
namespace gf = kiln::gate::functions;
const KilnPlayersGateInternalApi* players_gate() {
    static KilnPlayersGateInternalApi p{};
    p.movement_clock = [](uint32_t entity, uint32_t connection, uint64_t step, uint32_t now) {
        return entity == 1 && connection == 77 && step == 10 ? now - 2 : now;
    };
    return &p;
}
#include "air_step.inc"
}  // namespace

int main() {
    kiln_rules_test::GfHost host;
    bool open = true, dead = false, sitting = false;
    constexpr int64_t period = 16666667;
    int64_t time = 100 * period, delta = 3 * period;
    int actor{}, ctx{};
    host.symbols = {{gf::combat::actorStateTest::kSymbol, 1}, {gf::gameplay::programTime::kSymbol, 2},
                    {gf::rules::stepDelta::kSymbol, 3}};
    host.custom_call_with_frame = [&](uintptr_t target, KilnCallFrame* f, uint32_t) {
        if (target == 1) {
            assert(f->gpr[0] == reinterpret_cast<uintptr_t>(&actor));
            f->rax = f->gpr[1] == kHangGliding ? open : f->gpr[1] == kDead ? dead : sitting;
        } else {
            assert(f->gpr[0] == reinterpret_cast<uintptr_t>(&ctx));
            *reinterpret_cast<int64_t*>(f->gpr[1]) = target == 2 ? time : delta;
            f->rax = f->gpr[1];
        }
        return true;
    };
    host.rebuild();
    gf::bind(host.table());
    g_owner = 1;
    g_sitting = 9;
    uint32_t clock{}, ticks{};
    auto read = [&](uint32_t connection = 77) { return ti_air_step(&ctx, &actor, 1, connection, 10, &clock, &ticks); };
    assert(ti_air_step(nullptr, nullptr, 0, 0, 0, nullptr, nullptr) == KILN_OK);
    assert(read() == KILN_OK && clock == 98 && ticks == 3);
    assert(read(0) == KILN_OK && clock == 100 && ticks == 3);
    time = 98 * period;
    delta = period;
    assert(read(0) == KILN_OK && clock == 98 && ticks == 1);
    open = false;
    assert(read() != KILN_OK);
    open = dead = true;
    assert(read() != KILN_OK);
    dead = false;
    sitting = true;
    assert(read() != KILN_OK);
    sitting = false;
    delta = 0;
    assert(read() != KILN_OK);
    std::puts("air step: 8 checks passed");
}
