#!/usr/bin/env bash
# SPDX-License-Identifier: MIT
# kiln.content: resource patches and Kiln's base rules (bootpatch_test.cpp, baserules_test.cpp, host); the game's own texts (text_test.cpp, host: the loca hook, text() and text_info() over a fake lookup); content transactions (txn_test.cpp, host: store.cpp over a made-up memory with failing writes); field edits composed with the data rules over worlds (resource_rules_test.cpp, host: store.cpp and resource_rules.cpp over an arena, plain and under AddressSanitizer); the hook on the
# game's item lookup only when it is needed (itemfind_test.cpp, host: newcontent.cpp over a fake kiln.hooks table); a late
# kitbash reference written only by the world that has the clone, a hosted server world's clone only in server Pre
# (lateref_test.cpp, host, and under ThreadSanitizer); a copy of a building tool shown as itself where the game names it after its root base (shown_self_test.cpp, host, and under ThreadSanitizer; lateref_test.cpp's last case: the clone's root record and the hooks' handlers); a mod's data packs following its load: a reload re-applies them, a
# reload whose new files do not all read keeps them whole (packreload_test.cpp, host: content.cpp over the real packs.cpp and
# store.cpp), and a pack that throws partway leaves nothing of its mod behind (packundo_test.cpp: newcontent.cpp's pack
# journal; gdundo_test.cpp: gamedata's clones, config adds and other services' sections); a drop table patched before any caller walks it, whichever thread
# acquires it first (droptable_test.cpp, host: content.cpp's hook body, and under ThreadSanitizer); a sequence clone's names in a later world of the process (seqnames_test.cpp, host); the buff room (buffroom_test.cpp, host: the 4,096 reservation, its fallback, checked sizes, the map the game reads); the perk room (perkroom_test.cpp, host: the world's perk id map grown at a quiet point, every entry found, server/client parity); the sequence room (seqroom_test.cpp, host: the same for the action sequence map, the game's own insert after it, the doubts that leave the map alone); near memory
# (nearmem.cpp): the policy against simulated address spaces on the host (near_test.cpp: the layout of GitHub issue 14,
# the Wine layout, no free hole, budget, top and bottom of the address space), then the Windows side (nearwin.h) on a
# real fragmented address space under Wine, no game, with the walk's timing (near_win_test.cpp).
# Exit code 0 = every check passed.
#   KILN_OUT=<build dir> native/services/content/tests/run.sh
set -euo pipefail
here=$(cd "$(dirname "$0")" && pwd)
: "${KILN_OUT:=$here/../../../build}"
export KILN_OUT
out=$KILN_OUT/content-tests
mkdir -p "$out"
bash "$here/loot_test.sh"  # kiln.loot's pure listener loop and owner snapshots, host only
# Static input files only; loot_sigdb_test.py never launches or modifies either executable.
echo "== loot_sigdb_test.py"
if [[ -n ${KILN_CLIENT_EXE:-} && -n ${KILN_SERVER_EXE:-} ]]; then
  python3 -I "$here/altar_ui_guard_sigdb_test.py" --client "$KILN_CLIENT_EXE" --server "$KILN_SERVER_EXE"
  python3 -I "$here/gamedata_span_arena_sigdb_test.py" --client "$KILN_CLIENT_EXE" --server "$KILN_SERVER_EXE"
  python3 -I "$here/gamedata_template_room_sigdb_test.py" --client "$KILN_CLIENT_EXE" --server "$KILN_SERVER_EXE"
  python3 -I "$here/gamedata_buff_slots_sigdb_test.py" --client "$KILN_CLIENT_EXE" --server "$KILN_SERVER_EXE"
  python3 -I "$here/gamedata_buff_capture_sigdb_test.py" --client "$KILN_CLIENT_EXE" --server "$KILN_SERVER_EXE"
  python3 -I "$here/gamedata_sequence_room_sigdb_test.py" --client "$KILN_CLIENT_EXE" --server "$KILN_SERVER_EXE"
  python3 -I "$here/template_flags_sigdb_test.py" --client "$KILN_CLIENT_EXE" --server "$KILN_SERVER_EXE"
  python3 -I "$here/workshop_list_sigdb_test.py"  # every client build it finds a copy of
  # KILN_LOOT_ALSO_SERVER_EXES / KILN_LOOT_ALSO_CLIENT_EXES (':'-separated static copies): the other recorded builds, which get
  # kiln.loot v2's input checks too (the fill reads min/max/cap/players from the producer's record).
  also=()
  IFS=: read -ra servers <<<"${KILN_LOOT_ALSO_SERVER_EXES:-}"
  IFS=: read -ra clients <<<"${KILN_LOOT_ALSO_CLIENT_EXES:-}"
  for exe in "${servers[@]}"; do [[ -n $exe ]] && also+=(--also-server "$exe"); done
  for exe in "${clients[@]}"; do [[ -n $exe ]] && also+=(--also-client "$exe"); done
  python3 -I "$here/loot_sigdb_test.py" --client "$KILN_CLIENT_EXE" --server "$KILN_SERVER_EXE" "${also[@]}"
else
  echo "SKIP altar UI guard and loot context signatures: supply KILN_CLIENT_EXE and KILN_SERVER_EXE static copies"
fi
# Static input files only; shown_self_sigdb_test.py never launches or modifies an executable.
echo "== shown_self_sigdb_test.py"
if [[ -n ${KILN_SHOWN_CLIENT_EXES:-} ]]; then
  python3 -I "$here/shown_self_sigdb_test.py"
else
  echo "SKIP shown-item swap sites: supply KILN_SHOWN_CLIENT_EXES (':'-separated static copies of the client exes)"
fi
# Static input files only; loca_tables_sigdb_test.py never launches or modifies an executable (0.2.0-dev.32.17: the text
# pool's layout, and each lost probe holds content.loca_tables alone).
echo "== loca_tables_sigdb_test.py"
if [[ -n ${KILN_SHOWN_CLIENT_EXES:-} ]]; then
  IFS=: read -r -a loca_exes <<< "$KILN_SHOWN_CLIENT_EXES"
  python3 -I "$here/loca_tables_sigdb_test.py" "${loca_exes[@]/#/--exe=}"
else
  echo "SKIP text pool layout: supply KILN_SHOWN_CLIENT_EXES (':'-separated static copies of the client exes)"
fi
# Static input files only; difficulty_ui_steps_sigdb_test.py never launches or modifies an executable (0.2.0-dev.33.17: the world
# settings menu holds 32 steps per difficultyUi list, the schema's maxItems, on every client build of regmap/client it finds).
echo "== difficulty_ui_steps_sigdb_test.py"
python3 -I "$here/difficulty_ui_steps_sigdb_test.py"
# Static input files only; fog_live_sigdb_test.py never launches or modifies an executable (live fog: the fog update's
# site, the object's layout paired with the resource's reflection, the dirty bits, and nothing stored to those places after the
# site, on every archived client build; no match on the servers).
echo "== fog_live_sigdb_test.py"
python3 -I "$here/fog_live_sigdb_test.py"
bash "$here/bootpatch_test.sh"
bash "$here/resource_copy_test.sh"
bash "$here/baserules_test.sh"
bash "$here/altar_ui_guard_test.sh"
bash "$here/gamedata_span_arena_test.sh"
bash "$here/gamedata_template_room_test.sh"  # the template table of 16,384 places (gamedata_template_room.h): the switch, the guard, teardown
bash "$here/gamedata_buff_slots_test.sh"  # the 128-row player Buff slot room (gamedata_buff_slots.h): window policy, bank, cleanup, capture, refusal ring
bash "$here/gamedata_buff_capture_test.sh"  # explicitly-saved buff clone capture (gamedata_buff_capture.h): explicit rule, filtered capture header, R8 swap, TSan
bash "$here/ground_start_test.sh"
bash "$here/template_flags_test.sh"
bash "$here/villagercombat_test.sh"
bash "$here/villagercombat_collector_test.sh"
bash "$here/bootpatch_equiv_test.sh"
bash "$here/bootstruct_test.sh"
bash "$here/mergecolliders_test.sh"
bash "$here/bootview_test.sh"
# resource patches in a kiln-backend start (the committed archive generation)
bash "$here/bootview_eml_test.sh"
bash "$here/refs_test.sh"
echo "== txn-test (host)"
bash "$here/txn_test.sh"
bash "$here/resource_rules_test.sh"  # field edits of a resource composed with the data rules (resource_rules.cpp), plain and ASan
bash "$here/guard_code_test.sh"
echo "== seqnames-test (host)"
bash "$here/seqnames_test.sh"
bash "$here/seqworld_test.sh"
bash "$here/buffroom_test.sh"
bash "$here/perkroom_test.sh"
bash "$here/seqroom_test.sh"
bash "$here/creature_room_test.sh"  # the templates and action sequences left (creature_room.h, gamedata_creature_room.cpp): reading, the lines, the warning, who added what, the budgets with both lists bigger
bash "$here/gamedata_types_test.sh"
bash "$here/walk_test.sh"
bash "$here/itemtag_test.sh"
bash "$here/clone_components_test.sh"
bash "$here/buffclone_lists_test.sh"  # a buff clone's lists are its own: a value set on it leaves its base and other clones alone
bash "$here/pending_test.sh"
bash "$here/apply_report_test.sh"
bash "$here/itemfind_test.sh"
bash "$here/missing_item_texts_test.sh"  # the "Missing mod item" texts: English against en.json, the 11 locale files, the reader (missing_item_texts.h)
bash "$here/missing_input_test.sh"  # the attacks released while the held item is one this client lacks (missing_input.h)
bash "$here/lateref_test.sh"
bash "$here/first_world_items_test.sh"  # 33.41: a registry item whose like item has configs, in the first world of a process
bash "$here/refused_items_test.sh"  # 33.41: an item a world refuses has a stand-in, and takes its id back once it is accepted
bash "$here/shown_self_test.sh"  # the game's shown-item swap: a copy of a building tool shows as itself (shown_self.h)
bash "$here/droptable_test.sh"
bash "$here/packreload_test.sh"
bash "$here/join_steps_test.sh"  # a joined world's content-ready callbacks one step after a long ready check; a server world's in it
bash "$here/packundo_test.sh"
bash "$here/drop_appends_test.sh"  # G6b: the drops registry's appended stacks (newcontent.cpp, drop_walk.h)
bash "$here/gdundo_test.sh"
bash "$here/gd_rule_refs_test.sh"  # a data rule's reference takes its id; two mods, resets, the content sync
bash "$here/gd_sequence_parts_test.sh"  # 33.42: a change to a sequence's first part stays there on a joined game; what an older one reports
bash "$here/store_layout_test.sh"  # EMBER #3: leaf puts and the layout flag; a flush per value against one flush, measured
# the stamina impact templates' LifeTime (impactlife.h, kiln#116)
bash "$here/impactlife_test.sh"
bash "$here/menugroup_test.sh"
bash "$here/barber_test.sh"  # the barber's lists of mods' styles, the moved list noted for its header
bash "$here/text_test.sh"
bash "$here/registry_game_text_test.sh"  # dev.33 F: a game entry's own texts (nc_registry_game_texts, the client world's sync)
bash "$here/bootpack_test.sh"
bash "$here/menulayout_test.sh"
echo "== gear-test (host)"
bash "$here/gear_test.sh"
bash "$here/gear_frontend_test.sh"  # gearRules as a registry front-end: both ways, the same bytes
bash "$here/registry_claims_test.sh"
bash "$here/registry_compose_test.sh"
bash "$here/registry_schema_test.sh"
bash "$here/registry_generated_test.sh"
bash "$here/registry_regmap_test.sh"
bash "$here/registry_formulas_test.sh"
bash "$here/registry_raw_test.sh"
bash "$here/registry_review_test.sh"
bash "$here/registry_review2_test.sh"
bash "$here/registry_ir_test.sh"
bash "$here/registry_refs_test.sh"
bash "$here/registry_report_test.sh"
bash "$here/registry_saves_test.sh"
bash "$here/registry_writers_test.sh"
bash "$here/registry_runtime_writes_test.sh"
bash "$here/registry_model_test.sh"
bash "$here/registry_base_cache_test.sh"
bash "$here/registry_base_early_test.sh"
bash "$here/registry_decode_progress_test.sh"
bash "$here/registry_stage_test.sh"
bash "$here/registry_store_test.sh"
bash "$here/registry_live_test.sh"
bash "$here/registry_live_transactions_test.sh"
bash "$here/registry_live_taming_test.sh"
bash "$here/registry_live_visibility_test.sh"
bash "$here/registry_live_gamedata_test.sh"  # dev.32: buffs and abilities over kiln.gamedata's entries
bash "$here/registry_live_reauthor_test.sh"
bash "$here/registry_live_reauthor_cost_test.sh"
bash "$here/sync_export_cost_test.sh"  # host10s: the content sync's export at many mods' size, and the store's value revision
bash "$here/export_revision_test.sh"  # the real combiner, including change-and-undo and concurrent samples
bash "$here/registry_live_reauthor_tsan_test.sh"
bash "$here/registry_stage_review_test.sh"
bash "$here/registry_live_review_test.sh"
bash "$here/fog_render_test.sh"  # live fog: the render adapter over a simulated fog object, and under ThreadSanitizer
bash "$here/fog_live_wiring_test.sh"  # live fog: the live back-end's hand-over to the render route (a fake route)
echo "== pre-parts-test (host)"
bash "$here/pre_parts_test.sh"  # kiln.content's Pre timed part by part (dev.32.25)
echo "== recipe-water-test (host)"
bash "$here/recipe_water_test.sh"
bash "$here/gem_forge_station_test.sh"  # the station "gem-forge" of a recipe definition
bash "$here/recipe_unlock_test.sh"
bash "$here/recipe_list_test.sh"  # a workshop's recipe list as the running code has it (../../recipe_list.h)
echo "== near-test (host)"
g++ -std=c++20 -O1 -g -Wall -Wextra -fsanitize=address,undefined "$here/near_test.cpp" "$here/../nearmem.cpp" -o "$out/near-test"
"$out/near-test"
echo "== near-win-test (Wine)"
"$here/../../../build.sh" near-win-test pending-win-test write-batch-win write-batch-fault-win >/dev/null
export WINEPREFIX=$KILN_OUT/content-tests-pfx WINEDEBUG=-all WINEDLLOVERRIDES="mscoree=;mshtml=;winedbg.exe=d"
# no window may reach the desktop: an unset WAYLAND_DISPLAY means the desktop's wayland-0
unset DISPLAY; export WAYLAND_DISPLAY=kiln-no-display
mkdir -p "$WINEPREFIX"
[[ -f $WINEPREFIX/system.reg ]] || wine wineboot -i >/dev/null 2>&1
wine "$KILN_OUT/cmake/bin/content-tests/near-win-test.exe"

echo "== pending-win-test (Wine)"
wine "$KILN_OUT/cmake/bin/content-tests/pending-win-test.exe"

echo "== write-batch-win (Wine)"
wine "$KILN_OUT/cmake/bin/content-tests/write-batch-win.exe" test
wine "$KILN_OUT/cmake/bin/content-tests/write-batch-fault-win.exe"
