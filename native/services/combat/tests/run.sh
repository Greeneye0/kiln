#!/usr/bin/env bash
# kiln.combat attributes: ABI layout of v2 and the attribute-resource parser, on the host (no game, no Wine).
#   native/services/combat/tests/run.sh
# Real-resource checks run when KILN_ATTR_RESOURCE names the raw bytes of keen::AttributeContainerResource, or when
# KILN_GAME_DIR (a game or server folder, read only) and KILN_SERVER_EXE (a copy of its exe) are set: the script then
# extracts the resource with tools/kfc. Without either, only the synthetic checks run.
set -euo pipefail
here=$(cd "$(dirname "$0")" && pwd)
repo=$(cd "$here/../../../.." && pwd)
: "${KILN_OUT:=/tmp/kiln-combat-tests}"
out=$KILN_OUT/combat-tests
mkdir -p "$out"
# Inline before-hit subscriptions: actual worker snapshot/mutation and native entry points over fake leaves.
python3 -I - "$here/../combat.cpp" "$out/inline_hit_globals.h" "$out/inline_hit_under_test.h" <<'PYCODE'
from pathlib import Path
import sys
s=Path(sys.argv[1]).read_text()
a=s.index("kc::inlinehit::Callbacks g_inline_callbacks;")
b=s.index("thread_local void* t_conclusion_sys",a)
Path(sys.argv[2]).write_text(s[a:b].replace("void inline_caps();\n", ""))
a=s.index("uint8_t inline_class(")
b=s.index("struct ApplyHitFrame {",a)
c=s.index("KilnResult KILN_CALL t_hit_subscribe(")
d=s.index("const KilnCombatApi kTable = {",c)
Path(sys.argv[3]).write_text(s[a:b]+s[c:d])
PYCODE
g++ -std=c++20 -O1 -g -Wall -Wextra -pthread -fsanitize=address,undefined -D__fastcall= \
    -I"$here/../../../core/abi" -I"$out" "$here/inline_hit_test.cpp" -o "$out/inline-hit-test"
"$out/inline-hit-test"
# The same layout over the game's own reflection of every build Kiln has a type dump of, with that build's hook captures
# (combat.before_hit was off on every build until 0.2.0-dev.33.20: the record's fields are its bases').
g++ -std=c++20 -O1 -g -Wall -Wextra -fsanitize=address,undefined \
    -I"$here/../../../core/abi" -I"$here/../../../third_party" "$here/inline_hit_dump_test.cpp" -o "$out/inline-hit-dump-test"
"$out/inline-hit-dump-test" "$repo" "$repo"/sigdb/types/*/*.json
# the lazy fall taps' arm decision (fall_taps.h): fallStore never dropped under a worker's restore
g++ -std=c++20 -O1 -g -Wall -Wextra -fsanitize=address,undefined "$here/fall_taps_test.cpp" -o "$out/fall-taps-test"
"$out/fall-taps-test"
# The first rider may board after combat Pre. Use the real admission and combat callbacks over a fake installer.
python3 -I - "$here" "$out" <<'PYCODE'
from pathlib import Path
import sys
here, out = map(Path, sys.argv[1:])
combat = (here / "../combat.cpp").read_text()
i = combat.index("struct CombatTapSubs {")
j = combat.index("\n};", i) + 3
k = combat.index("void sync_mid_hooks(bool force_disarm, bool fast_path) {")
l = combat.index("void install_mid_hooks() {", k)
a = combat.index("static const KilnRiderFallCombatApi table")
b = combat.index("constexpr const char name[]", a)
(out / "rider_combat_under_test.h").write_text(
    combat[i:j] + "\nCombatTapSubs g_tap_subs;\n" + combat[k:l] + combat[a:b])
world = (here / "../../world/rider_fall.cpp").read_text()
a = world.index("KilnResult KILN_CALL begin(")
b = world.index("bool KILN_CALL suppress(", a)
(out / "rider_begin_under_test.h").write_text(world[a:b])
PYCODE
g++ -std=c++20 -O1 -g -Wall -Wextra -fsanitize=address,undefined -D__fastcall= -I"$here/../../../core/abi" -I"$out" \
    "$here/rider_fall_test.cpp" -o "$out/rider-fall-test"
"$out/rider-fall-test"
if [[ -z ${KILN_ATTR_RESOURCE:-} && -n ${KILN_GAME_DIR:-} && -n ${KILN_SERVER_EXE:-} ]]; then
  # AttributeContainerResource, the game's only one (listed by type; the GUID is not baked into the test)
  guid=$(cd "$out" && KILN_OUT="$out" python3 "$repo/tools/kfc/kfc.py" --game "$KILN_GAME_DIR" --exe "$KILN_SERVER_EXE" \
         list --type keen::AttributeContainerResource | head -1 | cut -d' ' -f1)
  (cd "$out" && KILN_OUT="$out" python3 "$repo/tools/kfc/kfc.py" --game "$KILN_GAME_DIR" --exe "$KILN_SERVER_EXE" \
         get "$guid" keen::AttributeContainerResource -o "$out/attributes.bin" >/dev/null)
  export KILN_ATTR_RESOURCE=$out/attributes.bin
fi
g++ -std=c++20 -O1 -g -Wall -Wextra -fsanitize=address,undefined \
    -I"$here/../../../core/abi" -I"$here/../../../plugins/emf/include" "$here/attr_test.cpp" -o "$out/attr-test"
"$out/attr-test"
# Exercise the actual ABI entry points (including owner writes) and all six checked slot reads over fake game leaves.
{
    sed -n '/^struct AttrPair {/,/^ShroudEnv g_shroud_env/p' "$here/../combat.cpp"
    sed -n '/^const AttrPair\* attr_pair_of(/,/^\/\/ ====\+ max health/{ /^\/\/ ====\+ max health/!p; }' "$here/../combat.cpp"
    sed -n '/^KilnResult attr_by(/,/^KilnResult t_attribute_add_by(/p' "$here/../combat.cpp"
    # combat_side()'s attribute read, the one creatureState.attributes.* reads through
    sed -n '/^    s\.attr_get = \[\]/,/^    };/{ s/^    s\.attr_get =/const auto combat_side_attr_get =/; p; }' "$here/../combat.cpp"
} > "$out/shroud_under_test.h"
g++ -std=c++20 -O1 -g -Wall -Wextra -fsanitize=address,undefined -D__fastcall= \
    -I"$here/../../../core/abi" -I"$out" "$here/shroud_test.cpp" -o "$out/shroud-test"
"$out/shroud-test"
# the entity pre-test of held hits (since 0.2.0-dev.27)
g++ -std=c++20 -O1 -g -Wall -Wextra -fsanitize=address,undefined \
    -I"$here/../../../core/abi" "$here/hold_test.cpp" -o "$out/hold-test"
"$out/hold-test"
# the HEAL correction for heals that change the Health attribute directly (heal_math.h): a handler's int.MaxValue
# ("heal to full") never wraps
g++ -std=c++20 -O1 -g -Wall -Wextra -fsanitize=address,undefined "$here/heal_math_test.cpp" -o "$out/heal-math-test"
"$out/heal-math-test"
# god mode when a player goes (god_table.h): the mods' god mode on a player id ends at the leave (player ids are reused)
sed -n '/^bool apply_health_target(/,/^}/p; /^Floors& floors_for(/p; /^void restore_floors(/,/^}/p;
        /^void god_floors(/,/^}/p; /^void KILN_CALL after_roster(/,/^}/p;
        /^KilnResult t_set_invulnerable(/,/^}/p; /^void KILN_CALL god_on_player(/,/^}/p;
        /^KilnResult t_set_health(.* {$/,/^}/p; /^KilnResult t_heal(.* {$/,/^}/p' "$here/../combat.cpp" > "$out/god_under_test.h"
g++ -std=c++20 -O1 -g -Wall -Wextra -fsanitize=address,undefined -I"$out" -I"$here/../../../core/abi" "$here/god_table_test.cpp" -o "$out/god-table-test"
"$out/god-table-test"
# a blow over several steps and the one-step hold (since 0.2.0-dev.33.31): the real hold, put-back and "already hit?"
# answer cut out of combat.cpp, in the game's step order
python3 -I - "$here/../combat.cpp" "$out" <<'PYCODE'
from pathlib import Path
import sys
s, out = Path(sys.argv[1]).read_text(), Path(sys.argv[2])
def cut(a, b):
    i = s.index(a)
    return s[i:s.index(b, i)]
(out / "repeat_hold_types.h").write_text(cut("struct HitBuf {", "struct Kill {") + cut("struct ReqState {", "std::mutex g_mu;"))
(out / "repeat_hold_under_test.h").write_text(
    cut("bool god_listed(", "// A villager with a combat body")
    + cut("// What a held hit counts for", "// kiln.combat.damage: the step")
    + cut("// A held hit and the game's", "// kiln.creature_control's retired-root deny"))
# Pre's own two halves around the handlers: what is a repeat and what is reported, then what is put back
(out / "repeat_hold_event.h").write_text(
    cut("bool is_player_id(", "bool god_listed(") + cut("KilnCombatEvent blank(", "// ====") + cut("struct Group {", "// A creature drop:"))
hit = Path(sys.argv[1]).with_name("reflected_hit.h").read_text()
i, j = hit.index("struct MaterialLayout {"), hit.index("inline void read_materials(")
(out / "repeat_hold_materials.h").write_text(
    hit[i:hit.index("inline MaterialLayout check_material_layout(", i)] + hit[j:hit.index("// The keen::ecs::HitEventFlags bits", j)])
(out / "repeat_hold_pre_report.h").write_text(cut("    // HURT / HEAL for held hits.", "    // FALL, regeneration and attribute HEAL"))
(out / "repeat_hold_pre_decide.h").write_text(cut("    // Apply HURT / HEAL decisions, then queue", "    uint32_t old;\n    bool hold, hold_changed;"))
PYCODE
g++ -std=c++20 -O1 -g -Wall -Wextra -fsanitize=address,undefined -I"$here/../../../core/abi" -I"$out" \
    "$here/repeat_hold_test.cpp" -o "$out/repeat-hold-test"
"$out/repeat-hold-test"
# death drops (drops_core.h): the corpse baseline, second-sighting reports, the claim before a first open (kiln#244)
g++ -std=c++20 -O1 -g -Wall -Wextra -pthread -fsanitize=address,undefined \
    -I"$here/../../../core/abi" "$here/drops_test.cpp" -o "$out/drops-test"
"$out/drops-test"
# Exercise the actual watch, scan, claim, listener changes and cancellation in Pre.
sed -n '/^void watch_corpse(/,/^void resolve_attributes_if_due(/{ /^void resolve_attributes_if_due(/!p; }
        /^KilnResult t_drop_claim(.* {$/,/^}/p' "$here/../combat.cpp" > "$out/drop_watch_under_test.h"
sed -n '/^            if ((interest .*KILN_COMBAT_DROPS.*!ev.is_player .*g_world_api)/,/^            if (interest .*KILN_COMBAT_DIED.*events.push_back(ev);/p' "$here/../combat.cpp" > "$out/drop_died_under_test.h"
sed -n '/^    \/\/ DROPS:/,/^    \/\/ Deliver\./p' "$here/../combat.cpp" > "$out/drop_pre_under_test.h"
sed -n '/^    \/\/ A handler that wants drops/,/^    \/\/ Falls: the decision/p' "$here/../combat.cpp" > "$out/drop_decide_under_test.h"
g++ -std=c++20 -O1 -g -Wall -Wextra -pthread -fsanitize=address,undefined -I"$here/../../../core/abi" -I"$out" \
    "$here/drop_watch_test.cpp" -o "$out/drop-watch-test"
"$out/drop-watch-test"
# the reflected layouts (since 0.2.0-dev.32.16): the transform view, damage requests' transforms, HitEventFlags bits by name
g++ -std=c++20 -O1 -g -Wall -Wextra -fsanitize=address,undefined -D__fastcall= \
    -I"$here/../../../core/abi" "$here/reflected_test.cpp" -o "$out/reflected-test"
"$out/reflected-test"
# revives (since 0.2.0-dev.33.23): the RevivedPlayerEvent queue walk, cut out of engine.cpp, over a fake events-in queue
python3 -I - "$here/../engine.cpp" "$out/revive_queue_under_test.h" <<'PYCODE'
from pathlib import Path
import sys
s = Path(sys.argv[1]).read_text()
a = s.index("// The events-in queue of a program")
b = s.index("}  // namespace kc", s.index("bool walk_parry_queue(", a))
Path(sys.argv[2]).write_text("namespace kc {\n" + s[a:b] + "}  // namespace kc\n")
PYCODE
g++ -std=c++20 -O1 -g -Wall -Wextra -fsanitize=address,undefined -D__fastcall= '-D__try=try' '-D__except(...)=catch (...)' \
    -I"$here/../../../core/abi" -I"$out" "$here/revive_queue_test.cpp" -o "$out/revive-queue-test"
"$out/revive-queue-test"
# blocks and parries (since Kiln 1.0): the HitEvent and ParryEvent walks out of the same cut, and their events
sed -n '/^\/\/ The hits a guard took and the parries/,/^\/\/ ====/{ /^\/\/ ====/!p; }' "$here/../combat.cpp" > "$out/guard_callbacks.h"
sed -n '/^constexpr KilnStr kGuardHit/,/^std::atomic<bool> g_guard_registered/{ /g_guard_service/!p; }; /^void guard_reader_status(/,/^}/p; /^void KILN_CALL register_blocks_and_parries(/,/^}/p' "$here/../combat.cpp" > "$out/guard_registration.h"
sed -n '/^        blocked.swap(g_blocked);/,/^        parried.swap(g_parried);/p' "$here/../combat.cpp" > "$out/guard_swap.h"
sed -n '/^        g_blocked.clear();/,/^        g_parried.clear();/p' "$here/../combat.cpp" > "$out/guard_reset.h"
g++ -std=c++20 -O1 -g -Wall -Wextra -fsanitize=address,undefined -D__fastcall= '-D__try=try' '-D__except(...)=catch (...)' \
    -I"$here/../../../core/abi" -I"$out" "$here/guard_queue_test.cpp" -o "$out/guard-queue-test"
"$out/guard-queue-test"
# kiln.combat.speed (Kiln's action speed, since 0.2.0-dev.31.30): rate table, routes, clock / graph / bow hooks over fakes;
# since 0.2.0-dev.32.9 the weapon classes, with the real keen::ItemRegistryResource when KILN_ITEMREG_RESOURCE names its
# bytes or the game folder is given as above (listed by type; the GUID is not baked into the test)
if [[ -z ${KILN_ITEMREG_RESOURCE:-} && -n ${KILN_GAME_DIR:-} && -n ${KILN_SERVER_EXE:-} ]]; then
  guid=$(cd "$out" && KILN_OUT="$out" python3 "$repo/tools/kfc/kfc.py" --game "$KILN_GAME_DIR" --exe "$KILN_SERVER_EXE" \
         list --type keen::ItemRegistryResource | head -1 | cut -d' ' -f1)
  (cd "$out" && KILN_OUT="$out" python3 "$repo/tools/kfc/kfc.py" --game "$KILN_GAME_DIR" --exe "$KILN_SERVER_EXE" \
         get "$guid" keen::ItemRegistryResource -o "$out/itemregistry.bin" >/dev/null)
  export KILN_ITEMREG_RESOURCE=$out/itemregistry.bin
fi
g++ -std=c++20 -O1 -g -Wall -Wextra -pthread -fsanitize=address,undefined \
    -I"$here/../../../core/abi" "$here/speed_test.cpp" -o "$out/speed-test"
"$out/speed-test"
# ... and under TSan (since 0.2.0-dev.32.37: set_rates_n against the bow site's staff and wand reads)
g++ -std=c++20 -O1 -g -Wall -Wextra -pthread -fsanitize=thread \
    -I"$here/../../../core/abi" "$here/speed_test.cpp" -o "$out/speed-test-tsan"
setarch "$(uname -m)" -R "$out/speed-test-tsan"
# The combo setter must remember an unavailable link and idle when its last rule goes away.
sed -n '/^KilnResult activate_combo(/,/^}/p; /^KilnResult KILN_CALL t_set_combo_handover(/,/^}/p; /^KilnResult KILN_CALL t_combo_handover_status(/,/^}/p' \
    "$here/../action_speed.cpp" > "$out/combo_setter.h"
g++ -std=c++20 -O1 -g -Wall -Wextra -pthread -fsanitize=address,undefined \
    -I"$here/../../../core/abi" -I"$out" "$here/combo_install_test.cpp" -o "$out/combo-install-test"
"$out/combo-install-test"
# Exercise both real creature setters with a partial or failed installation of the shared hooks.
sed -n '/^struct WrapSpec {/,/^};/p; /^WrapSpec g_wraps\[\] = {/,/^};/p; /^uint32_t creature_inputs(/,/^void KILN_CALL creature_world_event(/{ /^void KILN_CALL creature_world_event(/!p; }; /^KilnResult KILN_CALL t_set_creature_rates(/,/^}/p; /^KilnResult KILN_CALL t_set_remote_creature_instances(/,/^}/p; /^void KILN_CALL creature_world_event(/,/^}/p' \
    "$here/../action_speed.cpp" > "$out/creature_setters.h"
g++ -std=c++20 -O1 -g -Wall -Wextra -pthread -fsanitize=address,undefined \
    -I"$here/../../../core/abi" -I"$out" "$here/creature_speed_install_test.cpp" -o "$out/creature-install-test"
"$out/creature-install-test"
# creature attack speed (since 0.2.0-dev.33.3, creature_speed.h): the attack index, the table, the creature clock next to the
# players', presentation by exact instance, graph rebinds, the event-selection replay; ASan/UBSan, then TSan (threads)
g++ -std=c++20 -O1 -g -Wall -Wextra -pthread -fsanitize=address,undefined \
    -I"$here/../../../core/abi" "$here/creature_speed_test.cpp" -o "$out/creature-speed-test"
"$out/creature-speed-test"
g++ -std=c++20 -O1 -g -Wall -Wextra -pthread -fsanitize=thread \
    -I"$here/../../../core/abi" "$here/creature_speed_test.cpp" -o "$out/creature-speed-test-tsan"
setarch "$(uname -m)" -R "$out/creature-speed-test-tsan"
# the melee sampler bound to its sites (since 0.2.0-dev.31.31): hook bodies over fakes, ASan/UBSan, then TSan (threads)
g++ -std=c++20 -O1 -g -Wall -Wextra -pthread -fsanitize=address,undefined \
    -I"$here/../../../core/abi" "$here/sampler_test.cpp" -o "$out/sampler-test"
"$out/sampler-test"
g++ -std=c++20 -O1 -g -Wall -Wextra -pthread -fsanitize=thread \
    -I"$here/../../../core/abi" "$here/sampler_test.cpp" -o "$out/sampler-test-tsan"
setarch "$(uname -m)" -R "$out/sampler-test-tsan"
# the sampler's per-step cost without sanitizers (-O2), as the release DLL is built
g++ -std=c++20 -O2 -Wall -Wextra -pthread -I"$here/../../../core/abi" "$here/sampler_test.cpp" -o "$out/sampler-test-o2"
"$out/sampler-test-o2" | grep -E "^sampler: (one|all)"
# kiln.combat.hostility (Kiln.PlayerHostility, since 0.2.0-dev.31.33): group tables, the snapshot, each wrapped native's decision
g++ -std=c++20 -O1 -g -Wall -Wextra -pthread -fsanitize=address,undefined \
    -I"$here/../../../core/abi" "$here/hostility_test.cpp" -o "$out/hostility-test"
"$out/hostility-test"
g++ -std=c++20 -O1 -g -Wall -Wextra -pthread -fsanitize=thread \
    -I"$here/../../../core/abi" "$here/hostility_test.cpp" -o "$out/hostility-test-tsan"
setarch "$(uname -m)" -R "$out/hostility-test-tsan"
# the villager guard (since 0.2.0-dev.31.33): hits on and by villagers with a combat body, the clamp, records, floors; ASan/UBSan, then TSan
g++ -std=c++20 -O1 -g -Wall -Wextra -pthread -fsanitize=address,undefined "$here/guard_test.cpp" -o "$out/guard-test"
"$out/guard-test"
g++ -std=c++20 -O1 -g -Wall -Wextra -pthread -fsanitize=thread "$here/guard_test.cpp" -o "$out/guard-test-tsan"
setarch "$(uname -m)" -R "$out/guard-test-tsan"
# Ready with kiln.caps present and kiln.world unavailable must report the reason and return (the status lock held over
# the report deadlocked it: the timeout fails the run); ASan/UBSan like the other shelter tests
g++ -std=c++20 -O1 -g -Wall -Wextra -pthread -fsanitize=address,undefined -D__fastcall= -I"$here/../../npcai/tests/stubs" \
    -I"$here/../../../core/abi" "$here/../shelter.cpp" "$here/shelter_ready_test.cpp" -o "$out/shelter-ready-test"
timeout 10 "$out/shelter-ready-test"
# ... and on a build whose reflection lacks the keen::FactionType names (since 0.2.0-dev.32.16): off at Ready with the
# names in the row and the status, every hold refused
timeout 10 "$out/shelter-ready-test" no-factions
# bugs-1206: a revoked owner's holds end (the owner-retiring observer) and its later hold is refused
timeout 10 "$out/shelter-ready-test" owner-retire
timeout 10 "$out/shelter-ready-test" owner-retire-race
# combat.shelter's row follows kiln.world's ai.target binder (game update 27054986): aggro: false with the binder's reason
# while it refuses (no layout for this build, writes not ready), a changed reason re-reported, aggro: true once it applies
g++ -std=c++20 -O1 -g -Wall -Wextra -pthread -fsanitize=address,undefined -D__fastcall= -I"$here/../../npcai/tests/stubs" \
    -I"$here/../../../core/abi" "$here/../shelter.cpp" "$here/shelter_aggro_row_test.cpp" -o "$out/shelter-aggro-row-test"
timeout 10 "$out/shelter-aggro-row-test"
# the shelter (kiln.combat.shelter, 0.2.0-dev.32.1): the villager guard's civilian path for players: holds, hits on a
# sheltered player, the aggro scan's plan, the row text; ASan/UBSan, then TSan
g++ -std=c++20 -O1 -g -Wall -Wextra -pthread -fsanitize=address,undefined "$here/shelter_test.cpp" -o "$out/shelter-test"
"$out/shelter-test"
g++ -std=c++20 -O1 -g -Wall -Wextra -pthread -fsanitize=thread "$here/shelter_test.cpp" -o "$out/shelter-test-tsan"
setarch "$(uname -m)" -R "$out/shelter-test-tsan"
# kiln.combat.damage (0.2.0-dev.32.9, kiln#174): applyDamage's four sites over a fake frame, the record the dispatcher gets,
# what it may change (eax, the crit byte) and what is never touched; ASan/UBSan
g++ -std=c++20 -O1 -g -Wall -Wextra -fsanitize=address,undefined -I"$here/../../../core/abi" "$here/damage_test.cpp" -o "$out/damage-test"
"$out/damage-test"
# EntityDamagedEvent program_id and post-armour type-weight capture across unheld, held, weakspot and Kiln hits
g++ -std=c++20 -O1 -g -Wall -Wextra -fsanitize=address,undefined -I"$here/../../../core/abi" "$here/damaged_events_test.cpp" -o "$out/damaged-events-test"
"$out/damaged-events-test"
# Custom joint-attached hit shapes damage scaling and KilnCombatEvent metadata (since mod API 0.2.80)
g++ -std=c++20 -O1 -g -Wall -Wextra -fsanitize=address,undefined -I"$here/../../../core/abi" "$here/hit_shape_damage_test.cpp" -o "$out/hit-shape-damage-test"
"$out/hit-shape-damage-test"
# kiln.combat.resources (0.2.0-dev.32.37, Combat.OnCost / Combat.OnRegen): the cost reader's exit and the regeneration
# ramp's rate site over fake frames (the payer's reads, the check's view matched to a player, the dispatch decisions, a
# payment taking its check's answer), the kept answers and the player table under concurrent writers; ASan/UBSan, then TSan
g++ -std=c++20 -O1 -g -Wall -Wextra -pthread -fsanitize=address,undefined -I"$here/../../../core/abi" "$here/costregen_test.cpp" -o "$out/costregen-test"
"$out/costregen-test"
g++ -std=c++20 -O1 -g -Wall -Wextra -pthread -fsanitize=thread -I"$here/../../../core/abi" "$here/costregen_test.cpp" -o "$out/costregen-test-tsan"
setarch "$(uname -m)" -R "$out/costregen-test-tsan"
# kiln.combat.release (Combat.OnRelease, 0.2.0-dev.32.37): the shot's count, the event the dispatcher sees, the extra
# projectiles' yaw and consume, every spawn's direction and launch speed over fake memory; ASan/UBSan, then TSan (each
# worker's shot is its own)
g++ -std=c++20 -O1 -g -Wall -Wextra -pthread -fsanitize=address,undefined -I"$here/../../../core/abi" "$here/release_test.cpp" -o "$out/release-test"
"$out/release-test"
g++ -std=c++20 -O1 -g -Wall -Wextra -pthread -fsanitize=thread -I"$here/../../../core/abi" "$here/release_test.cpp" -o "$out/release-test-tsan"
setarch "$(uname -m)" -R "$out/release-test-tsan"
# kiln.combat.cast (SpellEvents.OnCastStart / OnCastReady / OnCast, 0.2.0-dev.32.37): which state changes are phases, the
# phase and release records, what each decision does to the state and the charge parameters, the refund waivers;
# ASan/UBSan, then TSan (the waivers are added and read on many workers)
g++ -std=c++20 -O1 -g -Wall -Wextra -pthread -fsanitize=address,undefined -I"$here/../../../core/abi" "$here/cast_test.cpp" -o "$out/cast-test"
"$out/cast-test"
g++ -std=c++20 -O1 -g -Wall -Wextra -pthread -fsanitize=thread -I"$here/../../../core/abi" "$here/cast_test.cpp" -o "$out/cast-test-tsan"
setarch "$(uname -m)" -R "$out/cast-test-tsan"

# Read-only environment observations: real slice-wrap coordinator and owner-draining subscriptions.
sed -n '/^void KILN_CALL on_world_event(/,/^}/p' "$here/../combat.cpp" > "$out/environment_world_event.h"
g++ -std=c++20 -O1 -g -Wall -Wextra -pthread -fsanitize=address,undefined \
    -I"$here/../../../core/abi" -I"$out" "$here/environment_damage_test.cpp" -o "$out/environment-damage-test"
"$out/environment-damage-test"
# Idle inline_caps() caching and immediate re-report on state/fault transitions.
python3 -I - "$here/../combat.cpp" "$out/inline_caps_under_test.h" <<'PYCODE'
from pathlib import Path
import sys
s = Path(sys.argv[1]).read_text()
a = s.index("void inline_caps() {")
b = s.index("\n}\n", a) + 3
Path(sys.argv[2]).write_text(s[a:b])
PYCODE
g++ -std=c++20 -O1 -g -Wall -Wextra -fsanitize=address,undefined -D__fastcall= \
    -I"$here/../../../core/abi" -I"$out" "$here/inline_caps_test.cpp" -o "$out/inline-caps-test"
"$out/inline-caps-test"
