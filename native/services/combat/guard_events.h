// SPDX-License-Identifier: MIT
// What a guard did, as kiln.combat events (since 0.2.0-dev.33.42): a blocked hit and a parry, from the records the two queue
// walks of engine.cpp copy. Pure, tested by tests/guard_queue_test.cpp.
#pragma once
#include "combat_internal.h"
#include "services/kiln_combat.h"

namespace kc::guard {

inline bool is_player(uint32_t e) { return e >= 1 && e <= 1023; }

// `ev` comes from combat.cpp blank(), the caller gives it its id. kiln_tag: the top byte of the impact ids of Kiln's own hits.
inline KilnCombatEvent blocked(KilnCombatEvent ev, const BlockedHit& h, uint32_t kiln_tag) {
    ev.target = h.target;
    ev.part = h.part;
    ev.attacker = h.attacker;
    ev.source = h.source;
    ev.hit_flags = h.flags;
    ev.attack_category = h.attack;
    ev.weapon_category = static_cast<uint8_t>(h.weapon);
    ev.weapon_category_id = h.weapon;
    ev.impact_id = h.impact;
    ev.origin = (h.impact & 0xFF000000u) == kiln_tag ? KILN_ORIGIN_KILN : KILN_ORIGIN_GAME;
    ev.is_player = is_player(h.target);
    ev.position = KilnVec3{h.position[0], h.position[1], h.position[2]};
    ev.material_a = h.material_a;
    ev.material_b = h.material_b;
    ev.stamina = h.stamina;
    // hit_flags has the build's own WasBlockBroken bit too; a listener reads cause, which means the same on every build
    ev.cause = h.broken ? 1 : 0;
    return ev;
}

// The position is the parrying player's, which the caller reads (the game's event has none).
inline KilnCombatEvent parried(KilnCombatEvent ev, const Parry& p) {
    ev.target = ev.part = p.blocker;
    ev.attacker = ev.source = p.attacker;
    ev.is_player = is_player(p.blocker);
    ev.stamina = p.stamina;
    return ev;
}

}  // namespace kc::guard
