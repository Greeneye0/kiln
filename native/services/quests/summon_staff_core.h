// SPDX-License-Identifier: MIT
// The two server decisions of the Summoning Staff. Only copied values cross the hook.
#pragma once

#include "survivors_core.h"

namespace kiln::survivors::staff {

struct Layout {
    int64_t guid = -1, position = -1, item = -1, world_storage = -1, kind = -1;
};

inline bool qualified(const Layout& l) {
    // kiln-game-value: sigdb (survivors/staff.guid, survivors/staff.position, spawn/actor_params.used_item) pins the verified SpawnActorParams offsets.
    return l.guid == 8 && l.position == 24 && l.item == 152 && l.world_storage > 0 && l.kind >= 0;
}

template <class Read, class Match>
bool placement(const Layout& l, uintptr_t params, Read read, Match match, KilnSurvivorStaff* s) {
    if (!s || !params || !qualified(l) || params > UINTPTR_MAX - static_cast<uintptr_t>(l.item) - sizeof(uint32_t)) return false;
    uint32_t item = 0;
    uint8_t guid[16];
    if (!read(params + static_cast<uintptr_t>(l.item), &item, sizeof item) || !item ||
        !read(params + static_cast<uintptr_t>(l.guid), guid, sizeof guid) || zero16(guid)) return false;
    const uint32_t npc = npc_id_of(guid);
    if (!npc || !match(npc, item)) return false;  // the tool also spawns a separate effect
    int64_t pos[3];
    if (!read(params + static_cast<uintptr_t>(l.position), pos, sizeof pos)) return false;
    // WorldTransform uses signed 32.32 fixed-point metres, as in kiln.spawn.
    constexpr double unit = 0x1p-32;
    *s = {sizeof *s, 0, npc, 0, {pos[0] * unit, pos[1] * unit, pos[2] * unit}};
    return true;
}

inline bool authority(const Layout& l, uintptr_t world, uintptr_t storage, uint8_t kind) {
    return world && storage && !kind && qualified(l) && storage >= world &&
           storage - world == static_cast<uintptr_t>(l.world_storage);
}

inline bool refused(const KilnSurvivorStaff& s, bool accepted, KilnSurvivorStaffFn fn) {
    if (!fn || !s.player || !s.npc_id) return false;
    return fn(&s, accepted) == 1 && !accepted;
}

}  // namespace kiln::survivors::staff
