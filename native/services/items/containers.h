// SPDX-License-Identifier: MIT
// kiln.items: containers that take only some items (containers.cpp). The table for Kiln.Blocks is containers_internal.h's, the
// rules are containers_logic.h's.
#pragma once
#include <memory>

#include "containers_logic.h"
#include "engine.h"

namespace kitems::containers {

// Kiln's own slot transfers (a mod's Items.Move, an equipment set) are not a player's: no filter counts for them. Set right
// around the gate call, which catches the game's faults itself, so no unwinding runs between the two.
inline thread_local uint32_t t_own = 0;
template <class Call>
auto own_transfer(Call&& call) {
    ++t_own;
    auto r = call();
    --t_own;
    return r;
}

// Inside the game's quick stack or move all (or one of a mod's): a slot transfer in there may not fail, it moves nothing.
inline thread_local uint32_t t_whole = 0;

using TableRef = std::shared_ptr<const Table>;
bool active();       // any filter is set (cheap: one load)
TableRef snapshot();
// The filter of a container of the server's world: its own, else its template's; null without one. `t` outlives the answer.
const Filter* filter_of(const Table& t, const Access& a, uint32_t container);
// Whether a player may not put `item` into `container` (the area deposit's rows ask it).
bool refuses(const Access& a, uint32_t container, uint32_t item);
// One refused try, told on the tick thread. Not told inside an area deposit: it passes by what does not take an item.
void note(uint32_t container, uint32_t player, uint32_t item, uint32_t kinds);
// The template an entity of this storage was made from (guarded). False: no such entity.
bool template_of(uintptr_t storage, uint32_t entity, Guid16* out);
bool templates_known();  // the entity map's layout checks out (resolve)
uint32_t acting_player(const void* tx);  // the transaction's operator, 0 when it cannot be read

void resolve();
KilnResult publish(const KilnApi* api, KilnOwner owner);
void set_step(uint64_t step);
void world_closed();  // the server world closed: placed containers' filters and waiting refusals go

}  // namespace kitems::containers
