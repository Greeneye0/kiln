// SPDX-License-Identifier: MIT
// Host tests for EntityDamagedEvent program_id and post-armour type-weight tracking across unheld, held/modified,
// weakspot merge-group, and Kiln true-damage paths (no EntityHurtEvent hold required when only DAMAGED is subscribed).
#include <cstddef>
#include <cstdint>
#include <cstdio>
#include <cstring>
#include <unordered_map>
#include <unordered_set>
#include <vector>

#include "../damage_core.h"
#include "../damaged_capture.h"
#include "services/kiln_combat.h"

namespace {

int g_fail = 0;
#define CHECK(cond)                                                          \
    do {                                                                     \
        if (!(cond)) {                                                       \
            ++g_fail;                                                        \
            std::printf("FAIL %s:%d: %s\n", __FILE__, __LINE__, #cond);      \
        }                                                                    \
    } while (0)

constexpr kc::HitFields kFields = [] {
    kc::HitFields f;
    f.target = 0x14;
    f.root_target = 0x28;
    f.source = 0x3C;
    f.root_source = 0x08;
    f.impact = 0x50;
    return f;
}();

uint64_t make_group(uint32_t root_target, uint32_t target, uint32_t impact) {
    uint8_t rec[0x150]{};
    std::memcpy(rec + kFields.target, &target, 4);
    std::memcpy(rec + kFields.root_target, &root_target, 4);
    std::memcpy(rec + kFields.impact, &impact, 4);
    return kc::hit_group(rec, kFields);
}

void test_abi_layout() {
    static_assert(sizeof(KilnCombatEvent) == 224, "KilnCombatEvent only grows at its end");
    static_assert(offsetof(KilnCombatEvent, program_id) == 140, "program_id must sit at offset 140");
    static_assert(offsetof(KilnCombatEvent, hit_shape_damage_factor) == 152 &&
                      offsetof(KilnCombatEvent, hit_shape_present) == 156 &&
                      offsetof(KilnCombatEvent, hit_shape_name) == 160,
                  "hit-shape fields appended at end of KilnCombatEvent");
    CHECK(sizeof(KilnCombatEvent) == 224);
    CHECK(offsetof(KilnCombatEvent, program_id) == 140);
}

void test_unheld_and_weakspot_capture() {
    kc::damaged::ActiveLandings active;
    kc::damage::Landing l;
    l.group = make_group(200, 201, 0xABCDu);  // weakspot 201 on root boss 200
    l.program_id = 0x62b4d50eu;
    l.final_value[0] = 25.0f;  // Cut
    l.final_value[4] = 75.0f;  // Ice

    // Nothing was held (EntityDamagedEvent only subscriber): every landing enters active.
    std::unordered_set<uint64_t> held_groups;
    kc::damaged::stage_unheld(active, {l}, held_groups);

    // impact_hit_conclusion calls applyHitToEntity up to 3 times (weakspot 201 -> parent 202 -> root 200),
    // overwriting copy.target while root_target stays 200. attach_damaged must keep the entry alive across calls.
    std::vector<kc::damaged::DamagedParts> damaged_parts;
    uint64_t next_id = 99;
    for (uint32_t level_target : {201u, 202u, 200u}) {
        KilnCombatEvent ev{};
        ev.size = sizeof ev;
        ev.kind = KILN_COMBAT_DAMAGED;
        ev.id = next_id++;
        ev.target = 200;  // fill_from_hit: the record's root target
        kc::damaged::level_identity(ev, level_target);
        CHECK(ev.target == level_target && ev.part == 200);  // each level reports itself; the root names the one hit
        kc::damaged::attach_damaged(active, make_group(200, level_target, 0xABCDu), false, ev, damaged_parts);
        CHECK(ev.program_id == 0x62b4d50eu);
    }
    {
        KilnCombatEvent plain{};
        plain.target = 300;  // a hit on the creature itself (no rootTarget): fill_from_hit gave the record's target
        kc::damaged::level_identity(plain, 300);
        CHECK(plain.target == 300 && plain.part == 300);
        KilnCombatEvent uncopied{};  // the record could not be copied: no root known, the level stands for it
        kc::damaged::level_identity(uncopied, 301);
        CHECK(uncopied.target == 301 && uncopied.part == 301);
    }

    CHECK(damaged_parts.size() == 3);
    CHECK(damaged_parts[0].id == 99 && damaged_parts[1].id == 100 && damaged_parts[2].id == 101);
    CHECK(damaged_parts[2].final_value[0] == 25.0f);
    CHECK(damaged_parts[2].final_value[4] == 75.0f);

    // Register with fake event_parts collector in Pre.
    std::unordered_map<uint64_t, const float*> registered;
    for (const auto& dp : damaged_parts) registered[dp.id] = dp.final_value;
    CHECK(registered.size() == 3 && registered[99][4] == 75.0f && registered[101][0] == 25.0f);

    // after_conclusion clears active landings for the next step (including dropped/immune hits that never called attach_damaged).
    active.clear();
    KilnCombatEvent ev{};
    damaged_parts.clear();
    kc::damaged::attach_damaged(active, make_group(200, 201, 0xABCDu), false, ev, damaged_parts);
    CHECK(ev.program_id == 0);
    CHECK(damaged_parts.empty());
}

void test_held_skips_step1_and_restores_on_release() {
    kc::damaged::ActiveLandings active;

    // Step 1: hit is held (e.g. EntityHurtEvent subscriber).
    kc::damage::Landing held_landing;
    held_landing.group = make_group(300, 300, 0x1111u);
    held_landing.program_id = 0x55556666u;
    held_landing.final_value[3] = 40.0f;  // Fire
    held_landing.final_value[6] = 60.0f;  // Lightning

    kc::damage::Landing unheld_landing;
    unheld_landing.group = make_group(301, 301, 0x2222u);
    unheld_landing.program_id = 0x77778888u;
    unheld_landing.final_value[1] = 10.0f;  // Pierce

    std::unordered_set<uint64_t> held_groups{held_landing.group};
    kc::damaged::stage_unheld(active, {held_landing, unheld_landing}, held_groups);

    // Held hit must NOT be in Step 1's active landings; unheld hit MUST be.
    KilnCombatEvent ev_unheld{};
    std::vector<kc::damaged::DamagedParts> dp1;
    kc::damaged::attach_damaged(active, unheld_landing.group, false, ev_unheld, dp1);
    CHECK(ev_unheld.program_id == 0x77778888u);
    CHECK(dp1.size() == 1);

    KilnCombatEvent ev_held_miss{};
    kc::damaged::attach_damaged(active, held_landing.group, false, ev_held_miss, dp1);
    CHECK(ev_held_miss.program_id == 0);
    CHECK(dp1.size() == 1);

    active.clear();

    // Step 2: after EntityHurtEvent modifies Amount, held hit moves from g_release into active.
    kc::damaged::stage_released(active, held_landing.group, 0x55556666u, true, held_landing.final_value);
    KilnCombatEvent ev_step2{};
    ev_step2.id = 105;
    std::vector<kc::damaged::DamagedParts> dp2;
    kc::damaged::attach_damaged(active, held_landing.group, false, ev_step2, dp2);
    CHECK(ev_step2.program_id == 0x55556666u);
    CHECK(dp2.size() == 1);
    CHECK(dp2[0].id == 105);
    CHECK(dp2[0].final_value[3] == 40.0f);
    CHECK(dp2[0].final_value[6] == 60.0f);
}

void test_kiln_true_damage_stays_zero_and_unattributed() {
    kc::damaged::ActiveLandings active;
    const float junk[KILN_DAMAGE_TYPES] = {99.0f};
    const uint64_t grp = make_group(400, 400, 0xcb000001u);
    kc::damaged::stage_released(active, grp, 0x12345678u, true, junk);

    KilnCombatEvent ev{};
    ev.id = 200;
    std::vector<kc::damaged::DamagedParts> dp;
    kc::damaged::attach_damaged(active, grp, /*kiln=*/true, ev, dp);
    CHECK(ev.program_id == 0);
    CHECK(dp.empty());
}

void test_damage_interest_mask_check() {
    const uint32_t m_damaged = KILN_COMBAT_MASK(KILN_COMBAT_DAMAGED);
    const uint32_t m_hurt = KILN_COMBAT_MASK(KILN_COMBAT_HURT);
    const uint32_t m_heal = KILN_COMBAT_MASK(KILN_COMBAT_HEAL);
    const uint32_t m_died = KILN_COMBAT_MASK(KILN_COMBAT_DIED);
    CHECK(kc::damaged::wants_damage_capture(m_damaged));
    CHECK(kc::damaged::wants_damage_capture(m_hurt));
    CHECK(kc::damaged::wants_damage_capture(m_heal));
    CHECK(!kc::damaged::wants_damage_capture(m_died));
    CHECK(!kc::damaged::wants_damage_capture(0));
}

void test_repeated_zone_ticks_same_impact_and_bounds() {
    kc::damaged::ActiveLandings active;
    const uint32_t zone_impact = 0x77771111u;
    const uint32_t zone_prog = 0x396274c4u;
    const std::unordered_set<uint64_t> none_held;

    // Consecutive unheld ticks with the exact same impact_id and target must each capture fresh metadata.
    for (int tick = 0; tick < 3; ++tick) {
        kc::damage::Landing l;
        l.group = make_group(500, 501, zone_impact);  // weakspot 501 on creature 500
        l.program_id = zone_prog;
        l.final_value[4] = 20.0f + static_cast<float>(tick);
        kc::damaged::stage_unheld(active, {l}, none_held);

        KilnCombatEvent ev{};
        ev.id = static_cast<uint64_t>(300 + tick);
        std::vector<kc::damaged::DamagedParts> dp;
        kc::damaged::attach_damaged(active, make_group(500, 500, zone_impact), false, ev, dp);
        CHECK(ev.program_id == zone_prog);
        CHECK(dp.size() == 1);
        CHECK(dp[0].id == ev.id);
        CHECK(dp[0].final_value[4] == 20.0f + static_cast<float>(tick));
        active.clear();
    }

    // max_parts bound keeps g_damaged_parts bounded without dropping program_id on the event.
    kc::damage::Landing cap_l;
    cap_l.group = make_group(502, 502, zone_impact);
    cap_l.program_id = zone_prog;
    cap_l.final_value[4] = 10.0f;
    kc::damaged::stage_unheld(active, {cap_l}, none_held);
    std::vector<kc::damaged::DamagedParts> bounded;
    for (uint64_t i = 0; i < 4; ++i) {
        KilnCombatEvent ev{};
        ev.id = 400 + i;
        kc::damaged::attach_damaged(active, cap_l.group, false, ev, bounded, /*max_parts=*/2);
        CHECK(ev.program_id == zone_prog);
    }
    CHECK(bounded.size() == 2);
}

}  // namespace

int main() {
    test_abi_layout();
    test_unheld_and_weakspot_capture();
    test_held_skips_step1_and_restores_on_release();
    test_kiln_true_damage_stays_zero_and_unattributed();
    test_damage_interest_mask_check();
    test_repeated_zone_ticks_same_impact_and_bounds();
    std::printf("damaged_events_test: %s (%d failures)\n", g_fail ? "FAIL" : "ok", g_fail);
    return g_fail ? 1 : 0;
}
