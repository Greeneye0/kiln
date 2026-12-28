// SPDX-License-Identifier: MIT
// Host unit tests for custom hit-shape damage scaling and KilnCombatEvent metadata (hit_shape_damage.h).
#include <cmath>
#include <cstddef>
#include <cstdio>
#include <cstdlib>
#include <cstring>
#include <limits>

#include "../hit_shape_damage.h"
#include "../hold_filter.h"

namespace {

int g_checks = 0;

void check(bool cond, const char* msg) {
    ++g_checks;
    if (!cond) {
        std::fprintf(stderr, "FAIL: %s\n", msg);
        std::abort();
    }
}

void test_abi_layout() {
    static_assert(sizeof(KilnCombatEvent) == 232, "KilnCombatEvent must be 232 bytes");
    static_assert(offsetof(KilnCombatEvent, hit_shape_damage_factor) == 152);
    static_assert(offsetof(KilnCombatEvent, hit_shape_present) == 156);
    static_assert(offsetof(KilnCombatEvent, hit_shape_name) == 160);
    static_assert(sizeof(KilnHitShapeHitInfo) == 80);
    check(sizeof(KilnCombatEvent) == 232, "KilnCombatEvent 232B");
}

void test_apply_factor() {
    bool zh = false;
    // Default 1.0 passes damage unchanged
    check(kc::hitshape::apply_factor(-100, 1.0f, &zh) == -100 && !zh, "1.0x unchanged");
    // Weakspot 2.0x and custom 10.0x (no artificial balance cap)
    check(kc::hitshape::apply_factor(-100, 2.0f, &zh) == -200 && !zh, "2.0x doubles damage");
    check(kc::hitshape::apply_factor(-100, 10.0f, &zh) == -1000 && !zh, "10.0x uncapped");
    // Armored shell 0.25x
    check(kc::hitshape::apply_factor(-100, 0.25f, &zh) == -25 && !zh, "0.25x quarters damage");
    // Rounding: half-away-from-zero (std::llround) matching engine's Sum
    check(kc::hitshape::apply_factor(-1, 0.5f, &zh) == -1 && !zh, "-1 * 0.5 rounds to -1");
    check(kc::hitshape::apply_factor(-3, 0.5f, &zh) == -2 && !zh, "-3 * 0.5 rounds to -2");
    check(kc::hitshape::apply_factor(-1, 0.49f, &zh) == 0 && zh, "-1 * 0.49 rounds to 0 and flags zeroed_hurt");
    // Rounding tiny damage with 0.25x rounds to 0 and flags zeroed_hurt
    check(kc::hitshape::apply_factor(-1, 0.25f, &zh) == 0 && zh, "-1 * 0.25 rounds to 0 and flags zeroed_hurt");
    // Zero damage factor sets health_change to 0 AND sets zeroed_hurt so EntityHurtEvent still fires
    check(kc::hitshape::apply_factor(-100, 0.0f, &zh) == 0 && zh, "0.0x zeroes damage and flags zeroed_hurt");
    // Heals (positive health_change) and zero hits pass through unaffected
    check(kc::hitshape::apply_factor(50, 2.0f, &zh) == 50 && !zh, "heal unaffected by 2.0x");
    check(kc::hitshape::apply_factor(50, 0.0f, &zh) == 50 && !zh, "heal unaffected by 0.0x");
    check(kc::hitshape::apply_factor(0, 2.0f, &zh) == 0 && !zh, "zero hit unaffected");
    // Negative / NaN / Inf factors treated safely as no-op
    check(kc::hitshape::apply_factor(-100, -2.0f, &zh) == -100 && !zh, "negative factor ignored");
    check(kc::hitshape::apply_factor(-100, std::numeric_limits<float>::quiet_NaN(), &zh) == -100 && !zh, "NaN ignored");
    check(kc::hitshape::apply_factor(-100, std::numeric_limits<float>::infinity(), &zh) == -100 && !zh, "Inf ignored");
    // Huge multiplier clamps safely without UB/overflow
    const int32_t clamped = kc::hitshape::apply_factor(-1000000, 1e9f, &zh);
    check(clamped == std::numeric_limits<int32_t>::min() + 1 && !zh, "overflow clamps cleanly");
}

void test_populate_event() {
    KilnCombatEvent ev{};
    kc::hitshape::populate_event(ev, nullptr);
    check(ev.hit_shape_present == 0 && ev.hit_shape_damage_factor == 1.0f && ev.hit_shape_name[0] == '\0',
          "null info clears fields and defaults factor to 1");

    KilnHitShapeHitInfo info{};
    info.size = sizeof info;
    info.found = 1;
    info.damage_factor = 0.25f;
    std::strcpy(info.name, "carapace_shell");
    kc::hitshape::populate_event(ev, &info);
    check(ev.hit_shape_present == 1 && ev.hit_shape_damage_factor == 0.25f &&
              std::strcmp(ev.hit_shape_name, "carapace_shell") == 0,
          "named hit shape populated");

    // Unnamed hit shape with custom factor
    info.name[0] = '\0';
    info.damage_factor = 3.5f;
    kc::hitshape::populate_event(ev, &info);
    check(ev.hit_shape_present == 1 && ev.hit_shape_damage_factor == 3.5f && ev.hit_shape_name[0] == '\0',
          "unnamed hit shape keeps factor and empty name");

    // 0.0 factor preserved
    info.damage_factor = 0.0f;
    std::strcpy(info.name, "shield_claw");
    kc::hitshape::populate_event(ev, &info);
    check(ev.hit_shape_present == 1 && ev.hit_shape_damage_factor == 0.0f &&
              std::strcmp(ev.hit_shape_name, "shield_claw") == 0,
          "0.0 factor preserved");
}

void test_active_propagated_lookup() {
    kc::hitshape::ActiveShapes active;
    KilnHitShapeHitInfo shell{};
    shell.size = sizeof shell;
    shell.found = 1;
    shell.damage_factor = 0.25f;
    std::strcpy(shell.name, "shell");

    KilnHitShapeHitInfo head{};
    head.size = sizeof head;
    head.found = 1;
    head.damage_factor = 2.0f;
    std::strcpy(head.name, "head");

    const uint64_t group = (uint64_t{400} << 32) | 99u;
    kc::hitshape::stage_active(active, group, -25, shell);
    kc::hitshape::stage_active(active, group, -200, head);
    // Smaller later hit on same impact group must not overwrite the larger winning hit
    kc::hitshape::stage_active(active, group, -10, shell);

    // Propagated applyHit on root creature (target overwritten to root -> populate_event(nullptr) left hit_shape_present == 0)
    KilnCombatEvent dev{};
    kc::hitshape::populate_event(dev, nullptr);
    kc::hitshape::attach_active(active, group, dev);
    check(dev.hit_shape_present == 1 && dev.hit_shape_damage_factor == 2.0f &&
              std::strcmp(dev.hit_shape_name, "head") == 0,
          "propagated DAMAGED event recovers winning hit shape by group");

    // Equal-damage tie (e.g. after EntityHurtEvent hook equalized a multi-part group and leader was released first):
    // FIRST staged record MUST win (strict >, matching impact_hit_conclusion's jge keep).
    kc::hitshape::ActiveShapes tie_active;
    const uint64_t tie_group = (uint64_t{401} << 32) | 100u;
    kc::hitshape::stage_active(tie_active, tie_group, -150, head);
    kc::hitshape::stage_active(tie_active, tie_group, -150, shell);
    KilnCombatEvent tie_dev{};
    kc::hitshape::populate_event(tie_dev, nullptr);
    kc::hitshape::attach_active(tie_active, tie_group, tie_dev);
    check(tie_dev.hit_shape_present == 1 && tie_dev.hit_shape_damage_factor == 2.0f &&
              std::strcmp(tie_dev.hit_shape_name, "head") == 0,
          "equal-magnitude tie keeps first staged shape (head), matching game conclusion");

    // Higher-damage non-hit-shape hit (e.g. parent root collider) beating a lower-damage hit shape clears attribution
    // so EntityDamagedEvent is never mislabeled with the losing hit shape.
    kc::hitshape::ActiveShapes non_hs_active;
    const uint64_t non_hs_group = (uint64_t{402} << 32) | 101u;
    KilnHitShapeHitInfo none{};
    kc::hitshape::stage_active(non_hs_active, non_hs_group, -25, shell);
    kc::hitshape::stage_active(non_hs_active, non_hs_group, -100, none);
    KilnCombatEvent non_hs_dev{};
    kc::hitshape::populate_event(non_hs_dev, nullptr);
    kc::hitshape::attach_active(non_hs_active, non_hs_group, non_hs_dev);
    check(non_hs_dev.hit_shape_present == 0 && non_hs_dev.hit_shape_damage_factor == 1.0f && non_hs_dev.hit_shape_name[0] == '\0',
          "higher-damage non-hit-shape hit clears losing hit-shape attribution on EntityDamagedEvent");
}

void test_group_leader_zero_tie() {
    // Normal higher magnitude wins
    check(kc::hitshape::beats_group_leader(-25, false, -100, false), "larger magnitude wins");
    check(!kc::hitshape::beats_group_leader(-100, false, -100, false), "equal non-zero magnitude keeps first");
    // 0-damage non-hurt hit (e.g. blocked/0-damage collider) vs 0x-scaled hurt hit:
    // the was_hurt hit MUST become leader so EntityHurtEvent gets its hit-shape metadata.
    check(kc::hitshape::beats_group_leader(0, false, 0, true), "0x was_hurt beats non-hurt 0 hit");
    // Two 0x was_hurt hits: keep the first.
    check(!kc::hitshape::beats_group_leader(0, true, 0, true), "equal 0x was_hurt keeps first");
    // Non-hurt 0 hit never beats an existing 0x was_hurt leader.
    check(!kc::hitshape::beats_group_leader(0, true, 0, false), "non-hurt 0 loses to 0x was_hurt");
    // Real damage always beats a 0x was_hurt hit.
    check(kc::hitshape::beats_group_leader(0, true, -1, false), "non-zero damage beats 0x was_hurt");
    check(!kc::hitshape::beats_group_leader(-1, false, 0, true), "0x was_hurt loses to non-zero damage");
}

void test_abi_compat_both_ways() {
    // 1. Old 33.28..33.30 listener (152-byte struct) stepping over a 1.0 (232-byte) batch by events[0].size.
    KilnCombatEvent batch[2]{};
    batch[0].size = sizeof(KilnCombatEvent);
    batch[0].kind = KILN_COMBAT_HURT;
    batch[0].id = 11;
    batch[0].amount = 80;
    batch[0].material_a = 101;
    batch[0].material_b = 202;
    batch[0].hit_shape_present = 1;
    batch[0].hit_shape_damage_factor = 2.0f;
    std::strcpy(batch[0].hit_shape_name, "head");

    batch[1].size = sizeof(KilnCombatEvent);
    batch[1].kind = KILN_COMBAT_HURT;
    batch[1].id = 22;
    batch[1].amount = 40;
    batch[1].material_a = 303;
    batch[1].material_b = 404;

    const uint32_t stride = batch[0].size;
    check(stride == 232, "1.0 batch stride is 232");
    auto* base = reinterpret_cast<uint8_t*>(batch);
    // An older listener reads/writes only its 152-byte prefix via stride.
    auto* e0 = reinterpret_cast<KilnCombatEvent*>(base + 0 * stride);
    auto* e1 = reinterpret_cast<KilnCombatEvent*>(base + 1 * stride);
    check(e0->id == 11 && e0->material_b == 202 && e1->id == 22 && e1->material_b == 404,
          "old 152B listener sees both 232B events when stepping by events[0].size");
    e1->amount = 55;
    check(batch[1].amount == 55, "old 152B listener mutation lands in event 1");

    // 2. Old 33.28..33.30 drop_claim caller passing a 152-byte buffer (size = 152) with 0xCC guard canary after byte 152.
    KilnCombatEvent src{};
    src.size = sizeof(KilnCombatEvent);
    src.kind = KILN_COMBAT_DROPS;
    src.id = 77;
    src.target = 500;
    src.part = 501;
    src.material_a = 9;
    src.hit_shape_present = 1;
    std::strcpy(src.hit_shape_name, "never_copied");

    alignas(KilnCombatEvent) uint8_t buf152[232];
    std::memset(buf152, 0xCC, sizeof buf152);
    auto* out152 = reinterpret_cast<KilnCombatEvent*>(buf152);
    out152->size = 152;
    check(kc::hitshape::copy_event_out(out152, out152->size, src), "152B drop_claim succeeds");
    check(out152->size == 152 && out152->id == 77 && out152->target == 500 && out152->part == 501 && out152->material_a == 9,
          "152B drop_claim writes exact 152B prefix");
    for (size_t i = 152; i < sizeof buf152; ++i) check(buf152[i] == 0xCC, "152B drop_claim never overflows past byte 152");

    // 3. Old 32.37..33.27 drop_claim caller passing size == 0 (per pre-1.0 "any size field" doc) into 144-byte buffer.
    alignas(KilnCombatEvent) uint8_t buf144[232];
    std::memset(buf144, 0xCC, sizeof buf144);
    auto* out144 = reinterpret_cast<KilnCombatEvent*>(buf144);
    out144->size = 0;
    check(kc::hitshape::copy_event_out(out144, out144->size, src), "size=0 legacy drop_claim succeeds");
    check(out144->size == 144 && out144->id == 77 && out144->target == 500 && out144->part == 501,
          "size=0 legacy drop_claim writes 144B prefix");
    for (size_t i = 144; i < sizeof buf144; ++i) check(buf144[i] == 0xCC, "size=0 drop_claim never overflows past byte 144");

    // 4. Too-small and huge/uninitialized garbage buffer sizes rejected without writing.
    alignas(KilnCombatEvent) uint8_t bufSmall[232];
    std::memset(bufSmall, 0xCC, sizeof bufSmall);
    auto* outSmall = reinterpret_cast<KilnCombatEvent*>(bufSmall);
    outSmall->size = 64;
    check(!kc::hitshape::copy_event_out(outSmall, outSmall->size, src), "64B drop_claim rejected");
    check(outSmall->size == 64 && bufSmall[8] == 0xCC, "rejected drop_claim writes nothing");

    alignas(KilnCombatEvent) uint8_t bufGarbage[232];
    std::memset(bufGarbage, 0xCC, sizeof bufGarbage);
    auto* outGarbage = reinterpret_cast<KilnCombatEvent*>(bufGarbage);
    outGarbage->size = 0xCCCCCCCCu;  // uninitialized MSVC debug stack fill under pre-1.0 "any size" contract
    check(!kc::hitshape::copy_event_out(outGarbage, outGarbage->size, src), "0xCCCCCCCC garbage size rejected");
    check(outGarbage->size == 0xCCCCCCCCu && bufGarbage[8] == 0xCC, "rejected garbage size writes nothing");
    outGarbage->size = 100000u;
    check(!kc::hitshape::copy_event_out(outGarbage, outGarbage->size, src), ">65536 size rejected");
    check(outGarbage->size == 100000u && bufGarbage[8] == 0xCC, "rejected >65536 size writes nothing");

    // 5. Full (232B) and larger future (300B) buffers get full 232B event and size == 232.
    KilnCombatEvent out232{};
    out232.size = 300;
    check(kc::hitshape::copy_event_out(&out232, out232.size, src), "300B future drop_claim succeeds");
    check(out232.size == 232 && out232.hit_shape_present == 1 && std::strcmp(out232.hit_shape_name, "never_copied") == 0,
          "future drop_claim writes 232B and sets size=232");
}

// A native plugin built for mod API 0.2.80 or 0.2.81 has the 224-byte event (33.37 to 33.41; it ends with hit_shape_name).
void test_abi_compat_224_bytes() {
    constexpr uint32_t kOld = 224;
    static_assert(offsetof(KilnCombatEvent, stamina) == kOld && offsetof(KilnCombatEvent, hit_shape_name) + 64 == kOld);
    // as the listener: it steps by events[0].size and changes a field of its own prefix
    KilnCombatEvent batch[2]{};
    for (uint32_t i = 0; i < 2; ++i) batch[i].size = sizeof(KilnCombatEvent), batch[i].id = 11 + i, batch[i].stamina = 70 + static_cast<int32_t>(i);
    std::strcpy(batch[1].hit_shape_name, "head");
    auto* second = reinterpret_cast<KilnCombatEvent*>(reinterpret_cast<uint8_t*>(batch) + batch[0].size);
    check(second->id == 12 && std::strcmp(second->hit_shape_name, "head") == 0, "a 224B listener finds the second event");
    second->amount = 55;
    check(batch[1].amount == 55 && batch[0].stamina == 70 && batch[1].stamina == 71, "its change lands, the new fields stay");
    // as the drop_claim caller: its 224 bytes are filled as before, and not one byte after them
    KilnCombatEvent src{};
    src.size = sizeof(KilnCombatEvent);
    src.target = 1005, src.hit_shape_present = 1, src.stamina = 25, src.weapon_category_id = 0x12345678u;
    std::strcpy(src.hit_shape_name, "head");
    alignas(KilnCombatEvent) uint8_t buf[sizeof(KilnCombatEvent) + 16];
    std::memset(buf, 0xCC, sizeof buf);
    auto* out = reinterpret_cast<KilnCombatEvent*>(buf);
    out->size = kOld;
    check(kc::hitshape::copy_event_out(out, out->size, src), "224B drop_claim succeeds");
    check(out->size == kOld && out->target == 1005 && out->hit_shape_present == 1 && std::strcmp(out->hit_shape_name, "head") == 0,
          "224B drop_claim has its whole event");
    for (size_t i = kOld; i < sizeof buf; ++i) check(buf[i] == 0xCC, "224B drop_claim never writes past byte 224");
}

}  // namespace

void test_propagated_part_attribution() {
    // Models applyDamage's ImpactHierarchy propagation path (handleHits == 0, propagateHits == 1):
    // HitCandidate.target (+0x94) is overwritten with parent (6800) while HitCandidate.part (+0x148)
    // retains the original struck child collider entity (6803 = shell, 6801 = head).
    kc::HitFields f{};
    f.target = 0x94;
    f.part = 0x148;
    f.root_target = 0xA0;
    f.source = 0xA4;
    f.root_source = 0x90;
    f.impact = 0xD4;
    check(f.fits(0x150), "real HitCandidate offsets including part fit in 0x150");

    uint8_t rec_shell[0x150]{};
    const uint32_t parent = 6800, shell_part = 6803, attacker = 1, impact = 777;
    std::memcpy(rec_shell + f.target, &parent, 4);
    std::memcpy(rec_shell + f.root_target, &parent, 4);
    std::memcpy(rec_shell + f.part, &shell_part, 4);
    std::memcpy(rec_shell + f.source, &impact, 4);
    std::memcpy(rec_shell + f.root_source, &attacker, 4);
    std::memcpy(rec_shell + f.impact, &impact, 4);

    check(kc::hit_part_id(rec_shell, f) == shell_part, "hit_part_id recovers child part when target was overwritten");
    const kc::HitEntities ent = kc::hit_entities(rec_shell, f);
    check(ent.target == parent && ent.part == shell_part && ent.attacker == attacker && ent.source == impact,
          "hit_entities keeps target=parent and reports part=child");
    check(kc::hit_group(rec_shell, f) == ((uint64_t{parent} << 32) | impact),
          "hit_group still merges all child parts under (parent, impact)");

    // Ordinary hit (plain creature): part == 0 falls back cleanly to target.
    uint8_t rec_plain[0x150]{};
    const uint32_t plain = 6825;
    std::memcpy(rec_plain + f.target, &plain, 4);
    std::memcpy(rec_plain + f.root_target, &plain, 4);
    check(kc::hit_part_id(rec_plain, f) == plain, "hit_part_id falls back to target when part == 0");
    check(kc::hit_entities(rec_plain, f).part == plain, "plain hit reports part == target");
}

int main() {
    test_abi_layout();
    test_apply_factor();
    test_populate_event();
    test_active_propagated_lookup();
    test_group_leader_zero_tie();
    test_abi_compat_both_ways();
    test_abi_compat_224_bytes();
    test_propagated_part_attribution();
    std::printf("hit-shape-damage-test: %d checks passed, 0 failed\n", g_checks);
    return 0;
}
