#!/usr/bin/env bash
# SPDX-License-Identifier: MIT
# Host tests of kiln.playerstate's pure parts (the client action leases, the hold point and its holders), with ASan/UBSan,
# and jump chooser signatures on optional read-only executable copies (KILN_SERVER_EXE / KILN_CLIENT_EXE):
#   KILN_OUT=<build dir> native/services/players/tests/run.sh
set -euo pipefail
here=$(cd "$(dirname "$0")" && pwd)
out=${KILN_OUT:?set KILN_OUT}/players-host-test
mkdir -p "$out"
flags=(-std=c++20 -O1 -g -pthread -Wall -Wextra -fsanitize=address,undefined -fno-sanitize-recover=undefined)
g++ "${flags[@]}" "$here/client_leases_test.cpp" -o "$out/client_leases_test"
"$out/client_leases_test"
g++ "${flags[@]}" "$here/held_inputs_test.cpp" -o "$out/held_inputs_test"
"$out/held_inputs_test"
g++ "${flags[@]}" -Werror -I"$here/../../../core/abi" "$here/player_input_test.cpp" -o "$out/player_input_test"
"$out/player_input_test"
g++ "${flags[@]}" "$here/knowledge_points_test.cpp" -o "$out/knowledge_points_test"
"$out/knowledge_points_test"
g++ "${flags[@]}" "$here/progression_caches_test.cpp" -o "$out/progression_caches_test"
"$out/progression_caches_test"
# the game's answers kept while nothing they depend on changed (KR-HV2G)
g++ "${flags[@]}" -Werror "$here/progression_kept_test.cpp" -o "$out/progression_kept_test"
"$out/progression_kept_test"
g++ "${flags[@]}" "$here/progression_refresh_test.cpp" -o "$out/progression_refresh_test"
"$out/progression_refresh_test"
g++ "${flags[@]}" -Werror "$here/progression_plan_test.cpp" -o "$out/progression_plan_test"
"$out/progression_plan_test"
# quest-reward notes: the game's XP announcements matched to quest rewards (0.2.0-dev.32.13)
g++ "${flags[@]}" -Werror "$here/progression_xp_tags_test.cpp" -o "$out/progression_xp_tags_test"
"$out/progression_xp_tags_test"
# Compile the production glue with host fakes; this models fault control flow, not Windows SEH.
g++ "${flags[@]}" -Wno-unused-function -Wno-unused-parameter -Wno-missing-field-initializers \
    '-D__except(x)=catch(...)' -I"$here/../../content/tests/host" -I"$here/../../../core/abi" -I"$here/../../../third_party" \
    "$here/progression_refresh_runtime_test.cpp" -Wl,--gc-sections -ffunction-sections -fdata-sections \
    -o "$out/progression_refresh_runtime_test"
"$out/progression_refresh_runtime_test"
# kiln.players' gameplay flag and its row (0.2.0-dev.32.17)
g++ "${flags[@]}" -Werror -I"$here/../../../core/abi" "$here/gameplay_flags_test.cpp" -o "$out/gameplay_flags_test"
"$out/gameplay_flags_test"
g++ "${flags[@]}" -Werror -I"$here/../../../core/abi" "$here/jump_test.cpp" -o "$out/jump_test"
# kiln.special_ability: the game's focus-full test, fire requests and the ring (kiln#259)
g++ "${flags[@]}" -Werror -I"$here/../../../core/abi" "$here/special_full_test.cpp" -o "$out/special_full_test"
"$out/special_full_test"
# ... and under TSan (the ring and the fire requests from job threads); TSan needs ASLR off on newer kernels
g++ -std=c++20 -O1 -g -pthread -Wall -Wextra -Werror -fsanitize=thread -I"$here/../../../core/abi" \
    "$here/special_full_test.cpp" -o "$out/special_full_test-tsan"
if command -v setarch >/dev/null && setarch "$(uname -m)" -R true 2>/dev/null; then
  setarch "$(uname -m)" -R "$out/special_full_test-tsan"
else
  "$out/special_full_test-tsan"
fi
"$out/jump_test"
# Character display text through the qualified kiln.items name reader (no engine pointers in the public API).
g++ "${flags[@]}" -Werror -I"$here/../../../core/abi" "$here/character_name_test.cpp" -o "$out/character_name_test"
"$out/character_name_test"
# Record copy bounds with the production layout resolver and no engine bindings.
sed -n -e '/^constexpr size_t kRecCopy/,/^} L;/p' -e '/^void load_layout()/,/^}/ { /g_has_transform =/!p; }' \
    "$here/../players.cpp" > "$out/player_record_layout.inc"
g++ "${flags[@]}" -Werror -I"$here/../../../core/abi" -I"$out" "$here/player_record_layout_test.cpp" -o "$out/player_record_layout_test"
"$out/player_record_layout_test"
# The Steam id of each player from the game log: refused connections, joins at the same moment (kiln#465).
g++ "${flags[@]}" -Werror "$here/log_tracker_test.cpp" "$here/../log_tracker.cpp" -o "$out/log_tracker_test"
"$out/log_tracker_test" "$here/../../../../mods/tests/players-test/fixtures"
bash "$here/spell_equipment_test.sh"
# The production roster diff assigns the join step used by input, holds and gear.
sed -n -e '/^constexpr uint32_t kRing =/p' -e '/^struct SlotState {/,/^std::array<SlotState,/p' \
    -e '/^std::string_view name_of(/p' -e '/^void push_event(/,/^}/p' "$here/../players.cpp" > "$out/roster.inc"
sed -n '/^    \/\/ Diff against the previous scan\./,/^    }$/p' "$here/../players.cpp" > "$out/roster_diff.inc"
g++ "${flags[@]}" -Werror -I"$here/../../../core/abi" -I"$out" "$here/roster_test.cpp" -o "$out/roster_test"
"$out/roster_test"
# Exercise the actual client and hosted world selection without engine symbols.
sed -n -e '/^struct Worlds {/,/^struct PtrSize {/ { /^struct PtrSize {/!p; }' \
    -e '/^KilnEntity KILN_CALL t_local_player(/,/^}/p' -e '/^bool seeks_ground(/,/^}/p' \
    "$here/../playerstate.cpp" > "$out/playerstate_worlds.inc"
sed -n -e '/^uint64_t replicated_flags(/,/^}/p' -e '/^void read_replicated(/,/^}/p' -e '/^void read_enemy_flags(/,/^}/p' \
    -e '/^void read_on_client(/,/^}/p' "$here/../playerstate.cpp" > "$out/playerstate_client.inc"
g++ "${flags[@]}" -Werror -I"$here/../../../core/abi" -I"$out" "$here/playerstate_worlds_test.cpp" -o "$out/playerstate_worlds_test"
"$out/playerstate_worlds_test"
# "Enemies nearby": the game's rule for one box (since 1.0)
g++ "${flags[@]}" -Werror -I"$here/../../../core/abi" "$here/near_enemies_test.cpp" -o "$out/near_enemies_test"
"$out/near_enemies_test"
# Merged buff reading (stock 38 + up to 112 bank rows from kiln.internal.buff_room v1 = 150 rows).
g++ "${flags[@]}" -Werror -I"$here/../../../core/abi" "$here/buff_merge_test.cpp" -o "$out/buff_merge_test"
"$out/buff_merge_test"
# Per-slot gear visibility pure logic, ABI layout and offline sigdb game-record verification (dev.33).
g++ "${flags[@]}" -Werror -I"$here/../../../core/abi" "$here/gear_visibility_test.cpp" -o "$out/gear_visibility_test"
"$out/gear_visibility_test"
g++ "${flags[@]}" -Werror '-D__except(x)=catch(...)' -I"$here/../../content/tests/host" -I"$here/../../../core/abi" \
    "$here/gear_visibility_runtime_test.cpp" -o "$out/gear_visibility_runtime_test"
"$out/gear_visibility_runtime_test"
# Player action holds state, 33.x/1.0 availability, classification, ranged filtering and Cut mask.
g++ "${flags[@]}" -Werror -I"$here/../../../core/abi" "$here/action_holds_test.cpp" -o "$out/action_holds_test"
"$out/action_holds_test"
python3 -I "$here/gear_visibility_sigdb_test.py" -v
# These are static input files, never launched. Follow the optional exe-dependent items/skills gates.
fail=0
echo "== action_holds_sigdb_test.py"
if [[ -n ${KILN_CLIENT_EXE:-} && -n ${KILN_SERVER_EXE:-} ]]; then
  python3 -I "$here/action_holds_sigdb_test.py" "$KILN_SERVER_EXE" "$KILN_CLIENT_EXE" || fail=1
else
  echo "SKIP action hold signatures: supply KILN_CLIENT_EXE and KILN_SERVER_EXE static copies"
fi
echo "== jump_sigdb_test.py"
if [[ -n ${KILN_CLIENT_EXE:-} && -n ${KILN_SERVER_EXE:-} ]]; then
  python3 -I "$here/jump_sigdb_test.py" --client "$KILN_CLIENT_EXE" --server "$KILN_SERVER_EXE" || fail=1
else
  echo "SKIP jump chooser signatures: supply KILN_CLIENT_EXE and KILN_SERVER_EXE static copies"
fi
echo "== special_full_sigdb_test.py"
if [[ -n ${KILN_CLIENT_EXE:-} && -n ${KILN_SERVER_EXE:-} ]]; then
  python3 -I "$here/special_full_sigdb_test.py" --client "$KILN_CLIENT_EXE" --server "$KILN_SERVER_EXE" || fail=1
else
  echo "SKIP focus test signatures: supply KILN_CLIENT_EXE and KILN_SERVER_EXE static copies"
fi
exit "$fail"
