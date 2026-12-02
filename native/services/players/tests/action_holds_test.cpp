// SPDX-License-Identifier: MIT
#include "../action_holds_state.h"

#include <cassert>

using namespace kiln::actionholds;

int main() {
    Holds holds;
    const PlayerKey player{1, 2, 3};
    const PlayerKey rejoined{1, 2, 5};
    const PlayerKey restarted{2, 2, 3};
    assert(!holds.active());
    assert(!holds.acquire(11, player, Move | Build, Move | Glide));
    assert(!holds.active());
    const auto both = holds.acquire(11, player, Move | Glide, Move | Glide);
    const auto second = holds.acquire(22, player, Glide, Move | Glide);
    assert(both && second && both != second);
    assert(holds.mask(player) == (Move | Glide));
    assert(!holds.mask(rejoined) && !holds.mask(restarted));
    assert(!holds.release(22, both));
    assert(holds.release(11, both));
    assert(holds.release(11, both));
    assert(holds.mask(player) == Glide);
    holds.retire(11);
    assert(holds.mask(player) == Glide);
    holds.retire(22);
    assert(!holds.active() && !holds.mask(player));

    assert(holds.acquire(22, player, Move, Move));
    holds.remove(player);
    assert(!holds.active());
    const auto next = holds.acquire(22, rejoined, Move, Move);
    assert(next && next != second && !holds.mask(player));
    holds.clear();
    assert(!holds.active());

    const auto local = holds.acquire(11, player, Move, Move | Glide);
    assert(local);
    assert(holds.acquire(22, player, Glide, Move | Glide, true));
    assert(holds.acquire(22, rejoined, Glide, Move | Glide, true));
    holds.remove_remote(player.entity, player.connection);
    assert(holds.mask(player) == Move && holds.mask(rejoined) == Glide);
    holds.clear_remote();
    assert(holds.mask(player) == Move && !holds.mask(rejoined));
    holds.clear();

    constexpr uint64_t jump = uint64_t{1} << 32;
    constexpr uint64_t glide = uint64_t{1} << 37;
    constexpr uint64_t sprint = uint64_t{1} << 54;
    constexpr uint64_t evade = uint64_t{1} << 31;
    constexpr uint64_t jump_and_glide = jump | glide;
    constexpr uint64_t move_bits = jump | sprint;
    Holds projected;
    const auto remote = projected.acquire(11, player, Move, Move, true);
    const auto baseline = projected.snapshot(player);
    assert(remote && baseline.newest == remote && baseline.actions == Move);
    const Confirmation ack{player, baseline.newest, 14, baseline.actions};
    assert(ack.covers(*projected.find(11, remote), 14));
    assert(!ack.covers(*projected.find(11, remote), 15));
    assert(!projected.find(22, remote));
    const auto overlap = projected.acquire(22, player, Move, Move, true);
    assert(projected.snapshot(player).newest == overlap);
    assert(!ack.covers(*projected.find(22, overlap), 14));
    const auto another_world = projected.acquire(11, restarted, Move, Move, true);
    assert(!ack.covers(*projected.find(11, another_world), 14));
    assert(projected.release(11, remote) && !projected.find(11, remote));

    InputRearm keys;
    assert(keys.filter(jump_and_glide, glide, jump_and_glide) == jump);
    assert(keys.filter(jump_and_glide, glide, jump_and_glide) == jump);
    assert(keys.filter(jump_and_glide, 0, jump_and_glide) == jump);
    assert(keys.filter(jump, 0, jump_and_glide) == jump);
    assert(keys.empty());
    assert(keys.filter(jump_and_glide, 0, jump_and_glide) == jump_and_glide);
    assert(keys.filter(sprint | evade, move_bits, jump_and_glide) == evade);
    assert(keys.filter(sprint | evade, 0, jump_and_glide) == (sprint | evade));

    InputRearm build_keys;
    constexpr uint64_t main = uint64_t{1} << 1, main_release = uint64_t{1} << 2;
    constexpr uint64_t contextual = uint64_t{1} << 3, contextual_hold = uint64_t{1} << 4;
    constexpr uint64_t primary_action = main | main_release, contextual_action = contextual | contextual_hold;
    const std::array build_groups{primary_action, contextual_action};
    const uint64_t building_edges = primary_action | contextual_action;
    assert(!build_keys.filter(main, primary_action, building_edges, build_groups));
    assert(!build_keys.filter(main_release, 0, building_edges, build_groups));
    assert(!build_keys.filter(0, 0, building_edges, build_groups) && build_keys.empty());
    assert(build_keys.filter(main, 0, building_edges, build_groups) == main);
    assert(!build_keys.filter(contextual, contextual_action, building_edges, build_groups));
    assert(build_keys.filter(contextual | contextual_hold | main, 0, building_edges, build_groups) == main);
    assert(!build_keys.filter(0, 0, building_edges, build_groups) && build_keys.empty());
    assert(build_keys.filter(contextual_hold, 0, building_edges, build_groups) == contextual_hold);

    Projection incoming;
    assert(!incoming.update(3, 8, 10, 0, Glide, Move | Glide));
    assert(incoming.update(3, 8, 10, 1, Glide, Move | Glide));
    assert(incoming.mask(3, 8, 10) == Glide);
    assert(!incoming.mask(4, 8, 10) && !incoming.mask(3, 9, 10) && !incoming.mask(3, 8, 11));
    assert(!incoming.update(3, 8, 10, 1, Move, Move | Glide));
    assert(!incoming.update(3, 8, 10, 2, Build, Move | Glide));
    assert(incoming.update(3, 8, 10, 2, 0, Move | Glide));
    assert(!incoming.mask(3, 8, 10));
    assert(!incoming.update(3, 8, 10, 1, Glide, Move | Glide));
    assert(incoming.update(3, 9, 10, 3, Move, Move | Glide));
    assert(incoming.mask(3, 9, 10) == Move && !incoming.mask(3, 8, 10));
    assert(!incoming.update(3, 8, 10, 2, Glide, Move | Glide));
    assert(incoming.update(4, 8, 11, 1, Move, Move | Glide));
    assert(incoming.mask(4, 8, 11) == Move);
    incoming.clear();
    assert(!incoming.mask(4, 8, 11));
}
