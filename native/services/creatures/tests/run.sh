#!/usr/bin/env bash
# Exercise the real queue, private copies' self-relative fields, villager brains and PreferTarget's claims on Linux with address and
# undefined-behaviour sanitizers.
set -euo pipefail
here=$(cd "$(dirname "$0")" && pwd)
: "${KILN_OUT:=/tmp/kiln-review-rulesq}"
mkdir -p "$KILN_OUT/creatures-tests"
g++ -std=c++20 -O1 -g -Wall -Wextra -pthread -ffunction-sections -fdata-sections -Wl,--gc-sections \
    -fsanitize=address,undefined -I"$here/stubs" -I"$here/../../../core/abi" -I"$here/../../../core/src" \
    -I"$here/../../../core/src/services" -I"$here/../../../third_party" \
    "$here/rules_queue_test.cpp" "$here/../../../core/src/services/game_functions_core.cpp" \
    -o "$KILN_OUT/creatures-tests/rules-queue-test"
"$KILN_OUT/creatures-tests/rules-queue-test"
# the same under ThreadSanitizer: job threads read the attack picks and the rule table while the tick publishes them, and the
# tables of conditions and handlers while they grow
g++ -std=c++20 -O1 -g -Wall -Wextra -pthread -ffunction-sections -fdata-sections -Wl,--gc-sections \
    -fsanitize=thread -I"$here/stubs" -I"$here/../../../core/abi" -I"$here/../../../core/src" \
    -I"$here/../../../core/src/services" -I"$here/../../../third_party" \
    "$here/rules_queue_test.cpp" "$here/../../../core/src/services/game_functions_core.cpp" \
    -o "$KILN_OUT/creatures-tests/rules-queue-test-tsan"
TSAN_OPTIONS="halt_on_error=1 ${TSAN_OPTIONS:-}" "$KILN_OUT/creatures-tests/rules-queue-test-tsan"
# Kiln's rule entries from a mod's JSON (arsenal.cpp) to the job threads: any condition slot, any handler id, the whole argument
g++ -std=c++20 -O1 -g -Wall -Wextra -pthread -ffunction-sections -fdata-sections -Wl,--gc-sections \
    -fsanitize=address,undefined,float-cast-overflow -fno-sanitize-recover=all -I"$here/stubs" -I"$here/../../../core/abi" \
    -I"$here/../../../core/src" -I"$here/../../../core/src/services" -I"$here/../../../third_party" \
    "$here/rule_kinds_test.cpp" "$here/../../../core/src/services/game_functions_core.cpp" \
    -o "$KILN_OUT/creatures-tests/rule-kinds-test"
"$KILN_OUT/creatures-tests/rule-kinds-test"
g++ -std=c++20 -O1 -g -Wall -Wextra -pthread -ffunction-sections -fdata-sections -Wl,--gc-sections \
    -fsanitize=address,undefined -fno-sanitize-recover=all -I"$here/stubs" -I"$here/../../../core/abi" \
    -I"$here/../../../core/src" -I"$here/../../../core/src/services" -I"$here/../../../third_party" \
    "$here/rules_buffs_test.cpp" "$here/../../../core/src/services/game_functions_core.cpp" \
    -o "$KILN_OUT/creatures-tests/rules-buffs-test"
"$KILN_OUT/creatures-tests/rules-buffs-test"
g++ -std=c++20 -O1 -g -Wall -Wextra -fsanitize=address,undefined -fno-sanitize-recover=all -I"$here/stubs" \
    -I"$here/../../../core/abi" "$here/copy_relative_test.cpp" -o "$KILN_OUT/creatures-tests/copy-relative-test"
"$KILN_OUT/creatures-tests/copy-relative-test"
# where an entity's template slot is, and that a component without a template part has none (Ai.Set, Ai.Get)
g++ -std=c++20 -O1 -g -Wall -Wextra -pthread -ffunction-sections -fdata-sections -Wl,--gc-sections \
    -fsanitize=address,undefined -fno-sanitize-recover=all -I"$here/stubs" -I"$here/../../../core/abi" \
    -I"$here/../../../core/src" -I"$here/../../../core/src/services" -I"$here/../../../third_party" \
    "$here/template_slot_test.cpp" "$here/../../../core/src/services/game_functions_core.cpp" \
    -o "$KILN_OUT/creatures-tests/template-slot-test"
"$KILN_OUT/creatures-tests/template-slot-test"
# villager brains (since 0.2.0-dev.31.33): the enemy brain of a villager with a combat body is off from his first step
g++ -std=c++20 -O1 -g -Wall -Wextra -fsanitize=address,undefined -fno-sanitize-recover=all -I"$here/stubs" \
    -I"$here/../../../core/abi" "$here/brains_test.cpp" -o "$KILN_OUT/creatures-tests/brains-test"
"$KILN_OUT/creatures-tests/brains-test"
# circle orders (since 0.2.0-dev.33.42): the game's own circling values written and put back, over a fake world
g++ -std=c++20 -O1 -g -Wall -Wextra -fsanitize=address,undefined -fno-sanitize-recover=all -I"$here/stubs" \
    -I"$here/../../../core/abi" "$here/circling_test.cpp" -o "$KILN_OUT/creatures-tests/circling-test"
"$KILN_OUT/creatures-tests/circling-test"
# PreferTarget (since 0.2.0-dev.32.2): the API, timer and expiry here, every byte through kiln.world's ai.target binder (a fake)
g++ -std=c++20 -O1 -g -Wall -Wextra -pthread -ffunction-sections -fdata-sections -Wl,--gc-sections \
    -fsanitize=address,undefined -fno-sanitize-recover=all -I"$here/stubs" -I"$here/../../../core/abi" \
    -I"$here/../../../core/src" -I"$here/../../../core/src/services" -I"$here/../../../third_party" \
    "$here/prefer_test.cpp" "$here/../../../core/src/services/game_functions_core.cpp" \
    -o "$KILN_OUT/creatures-tests/prefer-test"
"$KILN_OUT/creatures-tests/prefer-test"
# The shipped catalog knows the game's newest creatures (0.2.0-dev.32.7, Enshrouded Patch #2: the DLC pet, the new Scavengers)
g++ -std=c++20 -O1 -g -Wall -Wextra -fsanitize=address,undefined -fno-sanitize-recover=all \
    "$here/catalog_data_test.cpp" -o "$KILN_OUT/creatures-tests/catalog-data-test"
"$KILN_OUT/creatures-tests/catalog-data-test"
# creature_stats' formula values (since 0.2.0-dev.32.17): read from sigdb's addresses or refused, never a number of Kiln's
g++ -std=c++20 -O1 -g -Wall -Wextra -fsanitize=address,undefined -fno-sanitize-recover=all -I"$here/../../../core/abi" \
    "$here/stats_values_test.cpp" -o "$KILN_OUT/creatures-tests/stats-values-test"
"$KILN_OUT/creatures-tests/stats-values-test"
# a creature's XP factor (since 0.2.0-dev.33.31): unchanged up to what one kill's experience can hold, held past it
g++ -std=c++20 -O1 -g -Wall -Wextra -fsanitize=address,undefined -fno-sanitize-recover=all \
    "$here/xp_factor_test.cpp" -o "$KILN_OUT/creatures-tests/xp-factor-test"
"$KILN_OUT/creatures-tests/xp-factor-test"

# Typed NPC snapshots/replace-drop commands and synchronous calm over shifted reflected records.
g++ -std=c++20 -O1 -g -Wall -Wextra -pthread -fsanitize=address,undefined -fno-sanitize-recover=all \
    -I"$here/stubs" -I"$here/../../../core/abi" "$here/motion_test.cpp" -o "$KILN_OUT/creatures-tests/motion-test"
"$KILN_OUT/creatures-tests/motion-test"

# One-write replication programs: recorded and reordered type indices, partial registration failure and real pending
# bits in layers.cpp, including concurrent programs/slices. GC drops the unrelated Windows-only layer operations.
g++ -std=c++20 -O1 -g -Wall -Wextra -pthread -ffunction-sections -fdata-sections -Wl,--gc-sections \
    -fsanitize=address,undefined -fno-sanitize-recover=all -include cstdarg \
    -I"$here/stubs" -I"$here/../../../core/abi" "$here/program_marks_test.cpp" "$here/../layers.cpp" \
    -o "$KILN_OUT/creatures-tests/program-marks-test"
"$KILN_OUT/creatures-tests/program-marks-test"
"$KILN_OUT/creatures-tests/program-marks-test" kiln_creatures_marks_aggro
"$KILN_OUT/creatures-tests/program-marks-test" kiln_creatures_marks

# DynamicEnemyScaling invalidation (layers.cpp + refl.cpp): same-level HealthFactor changes, Stand -> Fight,
# proportional health scaling (no heal-to-full), no re-run when EnemyScaling reads as before, shifted reflection offsets.
g++ -std=c++20 -O1 -g -Wall -Wextra -fsanitize=address,undefined -fno-sanitize-recover=all \
    -I"$here/stubs" -I"$here/../../../core/abi" "$here/scaling_test.cpp" \
    -o "$KILN_OUT/creatures-tests/scaling-test"
"$KILN_OUT/creatures-tests/scaling-test"

# A top speed kept in a jump (since mod API 0.2.80): the tick's look at each body and the stage after the game's mover
g++ -std=c++20 -O1 -g -Wall -Wextra -pthread -fsanitize=address,undefined -fno-sanitize-recover=all -I"$here/stubs" \
    -I"$here/../../../core/abi" "$here/top_speed_test.cpp" "$here/../top_speed.cpp" -o "$KILN_OUT/creatures-tests/top-speed-test"
"$KILN_OUT/creatures-tests/top-speed-test"

# Animation state holds (After stage on locomotion_animation for downed villager poses)
g++ -std=c++20 -O1 -g -Wall -Wextra -fsanitize=address,undefined -fno-sanitize-recover=all -I"$here/stubs" \
    -I"$here/../../../core/abi" "$here/anim_state_test.cpp" -o "$KILN_OUT/creatures-tests/anim-state-test"

# This screen's own creature graphs (Before stage on client_update_animation_graph_2)
g++ -std=c++20 -O1 -g -Wall -Wextra -pthread -fsanitize=address,undefined -fno-sanitize-recover=all -I"$here/stubs" \
    -I"$here/../../../core/abi" "$here/anim_screen_test.cpp" -o "$KILN_OUT/creatures-tests/anim-screen-test"
"$KILN_OUT/creatures-tests/anim-screen-test"
"$KILN_OUT/creatures-tests/anim-state-test"

# Where in its clip a creature is (since mod API 0.2.80 (0.2.0-dev.33.37)): the walk and both calls over made-up graphs, instances and worlds
g++ -std=c++20 -O1 -g -Wall -Wextra -fsanitize=address,undefined -fno-sanitize-recover=all -I"$here/stubs" \
    -I"$here/../../../core/abi" "$here/anim_time_test.cpp" -o "$KILN_OUT/creatures-tests/anim-time-test"
"$KILN_OUT/creatures-tests/anim-time-test"

# The same stage beside kiln.playeranim's on one player's numbers. GC drops what the pose's stages need of their own service.
g++ -std=c++20 -O1 -Wall -Wextra -ffunction-sections -fdata-sections -I"$here/../../playeranim" -I"$here/../../../third_party" \
    -I"$here/../../playeranim/tests/platform" -I"$here/../../../core/abi" -c "$here/../../playeranim/numbers.cpp" \
    -o "$KILN_OUT/creatures-tests/pose-numbers.o"
g++ -std=c++20 -O1 -g -Wall -Wextra -pthread -ffunction-sections -fdata-sections -Wl,--gc-sections \
    -fsanitize=address,undefined -fno-sanitize-recover=all -I"$here/stubs" -I"$here/../../playeranim" -I"$here/../../../third_party" \
    -I"$here/../../../core/abi" "$here/one_player_test.cpp" "$KILN_OUT/creatures-tests/pose-numbers.o" \
    -o "$KILN_OUT/creatures-tests/one-player-test"
"$KILN_OUT/creatures-tests/one-player-test"

# Guard stop when enemy01 is disabled (clears guardEntityId + MK_AI directly; drops pending CMD_GUARD)
g++ -std=c++20 -O1 -g -Wall -Wextra -pthread -ffunction-sections -fdata-sections -Wl,--gc-sections \
    -fsanitize=address,undefined -fno-sanitize-recover=all -include cstdarg \
    -I"$here/stubs" -I"$here/../../../core/abi" "$here/guard_stop_test.cpp" "$here/../layers.cpp" \
    -o "$KILN_OUT/creatures-tests/guard-stop-test"
"$KILN_OUT/creatures-tests/guard-stop-test"

# control_target (since 1.0; CreatureRef.ControlledTarget): a ControlTarget command reads back pending at once and as the
# game's ControlCombatTarget.targetId after it, through the real queue and command run; failed sends, a release, a despawned
# target, a creature without the component, a world change and the answers without a value.
g++ -std=c++20 -O1 -g -Wall -Wextra -pthread -ffunction-sections -fdata-sections -Wl,--gc-sections \
    -fsanitize=address,undefined -fno-sanitize-recover=all -include cstdarg \
    -I"$here/stubs" -I"$here/../../../core/abi" "$here/control_target_test.cpp" \
    -o "$KILN_OUT/creatures-tests/control-target-test"
"$KILN_OUT/creatures-tests/control-target-test"
# make_noise & last_noise (since 1.0, kiln#425): reflected NoiseEvent emission, EntityTagContainer copy, and last heard noise readback
g++ -std=c++20 -O1 -g -Wall -Wextra -pthread -ffunction-sections -fdata-sections -Wl,--gc-sections \
    -fsanitize=address,undefined -fno-sanitize-recover=all -include cstdarg \
    -I"$here/stubs" -I"$here/../../../core/abi" "$here/noise_test.cpp" \
    -o "$KILN_OUT/creatures-tests/noise-test"
"$KILN_OUT/creatures-tests/noise-test"
# The commands' queues across server worlds (since 0.2.0-dev.33.24): a command queued as a world stops is not sent in the next.
g++ -std=c++20 -O1 -g -Wall -Wextra -pthread -ffunction-sections -fdata-sections -Wl,--gc-sections \
    -fsanitize=address,undefined -fno-sanitize-recover=all -include cstdarg \
    -I"$here/stubs" -I"$here/../../../core/abi" "$here/program_queue_test.cpp" "$here/../layers.cpp" \
    -o "$KILN_OUT/creatures-tests/program-queue-test"
"$KILN_OUT/creatures-tests/program-queue-test"

# Joint-attached creature hit shapes (since mod API 0.2.80): pose extraction, scale-following transform composition,
# live scale-change collider toggle pulse, >= 24 shapes / multiple shapes per joint, toggles and TSan concurrency.
g++ -std=c++20 -O1 -g -Wall -Wextra -pthread -fsanitize=address,undefined -fno-sanitize-recover=all \
    -I"$here/../../../core/abi" "$here/hit_shapes_test.cpp" \
    -o "$KILN_OUT/creatures-tests/hit-shapes-test"
"$KILN_OUT/creatures-tests/hit-shapes-test"
g++ -std=c++20 -O1 -g -Wall -Wextra -pthread -fsanitize=thread \
    -I"$here/../../../core/abi" "$here/hit_shapes_test.cpp" \
    -o "$KILN_OUT/creatures-tests/hit-shapes-test-tsan"
if command -v setarch >/dev/null && setarch "$(uname -m)" -R true 2>/dev/null; then
    TSAN_OPTIONS="halt_on_error=1 ${TSAN_OPTIONS:-}" setarch "$(uname -m)" -R "$KILN_OUT/creatures-tests/hit-shapes-test-tsan"
else
    TSAN_OPTIONS="halt_on_error=1 ${TSAN_OPTIONS:-}" "$KILN_OUT/creatures-tests/hit-shapes-test-tsan"
fi
if [[ -n ${KILN_CLIENT_EXE:-} && -n ${KILN_SERVER_EXE:-} ]]; then
    python3 -I "$here/hit_shapes_sigdb_test.py" --server "$KILN_SERVER_EXE" --client "$KILN_CLIENT_EXE"
fi
