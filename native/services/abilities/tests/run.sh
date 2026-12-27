#!/usr/bin/env bash
# SPDX-License-Identifier: MIT
# Host tests of kiln.abilities' native thunk decisions and the program verifier, with ASan/UBSan:
#   KILN_OUT=<build dir> native/services/abilities/tests/run.sh
set -euo pipefail
here=$(cd "$(dirname "$0")" && pwd)
out=${KILN_OUT:?set KILN_OUT}/abilities-host-test
mkdir -p "$out"
flags=(-std=c++20 -O1 -g -pthread -Wall -Wextra -fsanitize=address,undefined -fno-sanitize-recover=undefined
       -D__fastcall= -I"$here/.." -I"$here/../../../core/abi" -I"$here/../../../third_party")
g++ "${flags[@]}" "$here/natives_test.cpp" "$here/../verify.cpp" -o "$out/natives_test"
# the routers' hashes are checked against the game's 107 natives (tools/impact/data/natives.json)
"$out/natives_test" "$here/../../../../tools/impact/data/natives.json"
# 0.2.0-dev.32.37 (native-pool): the route table read by routers on several threads while the tick thread adds routes
tsan=("${flags[@]/-fsanitize=address,undefined/-fsanitize=thread}")
g++ "${tsan[@]}" "$here/route_tsan_test.cpp" -o "$out/route_tsan_test"
TSAN_OPTIONS=halt_on_error=1 "$out/route_tsan_test"

# TriggerSequence's "no input" (PlayerInputType.Count) per build from a fake kiln.types of 26430253 and 27054986
g++ "${flags[@]}" -I"$here/../../rules/tests/stubs" "$here/input_none_test.cpp" -o "$out/input_none_test"
"$out/input_none_test"

# item_use (since 0.2.0-dev.30.3): item_use.h's layout and verdicts against a fake kiln.types, and abilities.cpp's own
# t_item_use against a fake kiln.items, fake Actor / ActorInput components and a fake TriggerSequence.
python3 - "$here/../abilities.cpp" "$out/item_use_under_test.h" <<'PYCODE'
from pathlib import Path
import sys
s = Path(sys.argv[1]).read_text()
start = s.index("kab::use::Layout g_use;")
end = s.index("// ---- item-aware buff request:", start)
Path(sys.argv[2]).write_text(s[start:end])
PYCODE
g++ "${flags[@]}" -I"$out" "$here/item_use_test.cpp" -o "$out/item_use_test"
"$out/item_use_test"
# 1.0: harvest-swing state assistance (Grounded / MineOre) and synchronous + post-step sequence drop detection
g++ "${flags[@]}" "$here/sequence_assist_test.cpp" -o "$out/sequence_assist_test"
"$out/sequence_assist_test"
# kiln#339 (0.2.0-dev.33.17): a used item's entity tags (item_tags.h) on synthetic items and sequences; with
# KILN_ITEMTAGS_DIR (<guid>.item / <guid>.seq extracted with tools/kfc) also on the game's own sword, bow and arrow
g++ "${flags[@]}" "$here/item_tags_test.cpp" -o "$out/item_tags_test"
"$out/item_tags_test"
echo '#include "item_tags.h"' | g++ "${flags[@]}" -fsyntax-only -x c++ -
# ... and the fields it and item_use.h read by name, on every cached game exe (read-only copies, never run; none: SKIP)
python3 -I "$here/item_tags_types_test.py"

python3 -I - "$here/../abilities.cpp" "$out/buff_item_under_test.h" <<'PYCODE'
from pathlib import Path
import sys
s = Path(sys.argv[1]).read_text()
start = s.index("// ---- item-aware buff request:")
end = s.index("const KilnAbilitiesApi kTable = {", start)
Path(sys.argv[2]).write_text(s[start:end])
PYCODE
g++ "${flags[@]}" -I"$out" "$here/buff_item_test.cpp" "$here/../verify.cpp" -o "$out/buff_item_test"
"$out/buff_item_test"

# The impact pool watch's pure parts (impact_watch.h): layout check, thresholds, top programs, age table, control words;
# since 0.2.0-dev.31.33 fates, the creation ring, makers, the maker table, orphan counts, suspects and the cleanup's pick.
g++ "${flags[@]}" "$here/impact_watch_test.cpp" -o "$out/impact_watch_test"
"$out/impact_watch_test"
# 0.2.0-dev.33.10: off-tick kiln/control/impacts watcher and clean shutdown (ASan/UBSan + TSan).
mkdir -p "$out/iw-ctl-asan" "$out/iw-ctl-tsan"
g++ "${flags[@]}" "$here/impact_watch_control_test.cpp" -o "$out/impact_watch_control_test"
ASAN_OPTIONS=detect_leaks=0 "$out/impact_watch_control_test" "$out/iw-ctl-asan" "$here/../impact_watch.cpp" "$here/../abilities.cpp"
g++ "${tsan[@]}" "$here/impact_watch_control_test.cpp" -o "$out/impact_watch_control_test_tsan"
TSAN_OPTIONS=halt_on_error=1 "$out/impact_watch_control_test_tsan" "$out/iw-ctl-tsan" "$here/../impact_watch.cpp" "$here/../abilities.cpp"
# The watch's headers stand alone (review of kiln#116: impact_watch.h used std::memcmp/memcpy without <cstring>).
for h in impact_watch.h impact_settings.h; do echo "#include \"$h\"" | g++ "${flags[@]}" -fsyntax-only -x c++ -; done
# kiln.json "impacts" (impact_settings.h, since 0.2.0-dev.31.33): the stamina LifeTime and the orphan cleanup switches.
g++ "${flags[@]}" "$here/impact_settings_test.cpp" -o "$out/impact_settings_test"
"$out/impact_settings_test"

# Compile the actual Windows thunk body against a tiny fake dispatcher on the host.
python3 - "$here/../abilities.cpp" "$out/thunk_under_test.h" <<'PYCODE'
from pathlib import Path
import sys
source = Path(sys.argv[1]).read_text()
start = source.index("template <int I>\nNativeResult* __fastcall thunk")
end = source.index("\ntemplate <int... I>", start)
Path(sys.argv[2]).write_text(source[start:end])
PYCODE
g++ "${flags[@]}" -I"$out" "$here/thunk_test.cpp" -o "$out/thunk_test"
"$out/thunk_test"

python3 - "$here/../abilities.cpp" "$out/registration_under_test.h" "$out/slot_under_test.h" <<'PYCODE'
from pathlib import Path
import sys
source = Path(sys.argv[1]).read_text()
start = source.index("int add_kiln_native(")
end = source.index("\nKilnResult KILN_CALL t_native_register(", start)
registration = source[start:end]
start = source.index("void free_retired()")
end = source.index("\n// The program `id`", start)
registration += "\n" + source[start:end]
start = source.index("void dispatch_managed(")
end = source.index("\nstd::atomic<uint32_t> g_slow_logged", start)
registration += "\n" + source[start:end]
start = source.index("void check_programs_ready()")
end = source.index("\nvoid expire()", start)
registration += "\n" + source[start:end]
start = source.index("KilnResult KILN_CALL t_native_state(")
end = source.index("\nKilnResult KILN_CALL t_native_attach_state(", start)
Path(sys.argv[2]).write_text(registration + "\n" + source[start:end])
start = source.index("enum SlotKind")
end = source.index("\nstd::unordered_map<uint32_t, int> g_slot_of", start)
Path(sys.argv[3]).write_text(source[start:end])
# 0.2.0-dev.32.37: Kiln's own natives (kiln_owned_slot and t_native_declare first: t_native_unregister below uses it)
start = source.index("bool kiln_owned_slot(uint32_t hash)")
retire = source[start:source.index("\n// since 0.2.0-dev.29 (review P1, see the table)\nKilnResult KILN_CALL t_native_state(", start)] + "\n"
# bugs-1206: register_sync, take_off, release_owner and the owner-retiring observer
start = source.index("KilnResult KILN_CALL t_native_register_sync(")
retire += source[start:source.index("\nKilnResult KILN_CALL t_native_complete(", start)]  # t_native_unregister too (0.2.0-dev.32.37)
start = source.index("KilnResult release_owner(KilnOwner owner, int64_t wait_ns)")
retire += "\n" + source[start:source.index("// since 0.2.0-dev.29 (see the table)\nKilnResult KILN_CALL t_native_attach(", start)]
# 0.2.0-dev.32.37: t_native_declare_typed (Kiln's own natives keep their declaration)
start = source.index("KilnResult KILN_CALL t_native_declare_typed(")
retire += "\n" + source[start:source.index("\n// A Kiln native in a slot", start)]
Path(sys.argv[2]).with_name("retire_under_test.h").write_text(retire)
# 0.2.0-dev.32.37 (native-pool): the slot allocators; the routers and the routing of programs (dispatch_native,
# dispatch_routed, router_slot, ensure_routers, route_program, argc_of) and the natives' numbers (native_usage)
start = source.index("// A slot with a thunk: a wrap")
Path(sys.argv[2]).with_name("alloc_under_test.h").write_text(source[start:source.index("\n// ------", start)])
start = source.index("// ---- the routers (since 0.2.0-dev.32.37")
routing = source[start:source.index("\nvoid dispatch_inner(", start)]
start = source.index("int argc_of(uint32_t hash) {")
routing += "\n" + source[start:source.index("\n// ---- programs ----", start)]
start = source.index("// ---- routing a program's calls of Kiln natives")
routing += "\n" + source[start:source.index("// Verify + insert.", start)]
start = source.index("// ---- the natives' numbers")
routing += "\n" + source[start:source.index("// Lab self-test", start)]
Path(sys.argv[2]).with_name("routing_under_test.h").write_text(routing)
# the review's route_bench: the slot's dispatch (a wrap, a router, a Kiln native) as the thunk calls it
start = source.index("void dispatch_inner(")
Path(sys.argv[2]).with_name("dispatch_inner_under_test.h").write_text(source[start:source.index("\nint seh_dispatch(", start)])
PYCODE
g++ "${flags[@]}" -I"$out" "$here/registration_test.cpp" -o "$out/registration_test"
"$out/registration_test"
# the same with TSan: routers' calls on job threads while the tick thread registers natives, routes programs, takes an
# owner's natives off and registers one again with another argument count
g++ "${tsan[@]}" -I"$out" "$here/registration_test.cpp" -o "$out/registration_test_tsan"
TSAN_OPTIONS=halt_on_error=1 "$out/registration_test_tsan"
# what a router adds per call against a native's own thunk (the production thunk and dispatch, -O2, no sanitizer): a
# measurement printed for the notes; it fails only on a wrong answer
g++ -std=c++20 -O2 -pthread -DROUTE_BENCH -D__fastcall= -I"$here/.." -I"$here/../../../core/abi" -I"$here/../../../third_party" \
    -I"$out" "$here/registration_test.cpp" -o "$out/route_bench"
"$out/route_bench"

python3 - "$here/../abilities.cpp" "$out/watchdog_under_test.h" <<'PYCODE'
from pathlib import Path
import sys
s = Path(sys.argv[1]).read_text()
Path(sys.argv[2]).write_text(s[s.index("void watchdog_loop()"):s.index("void start_watchdog()")])
PYCODE
g++ "${flags[@]}" -I"$out" "$here/watchdog_test.cpp" -o "$out/watchdog_test"
"$out/watchdog_test"

python3 - "$here/../abilities.cpp" "$out/ecs_under_test.h" <<'PYCODE'
from pathlib import Path
import sys
s = Path(sys.argv[1]).read_text()
start = s.index("bool world_foreign()")
prefix = s[start:s.index("\n}\n", start) + 3]
Path(sys.argv[2]).write_text(prefix + s[s.index("const EcsView* ecs_for("):s.index("// ---- the watchdog")])
PYCODE
g++ "${flags[@]}" -I"$out" "$here/ecs_test.cpp" -o "$out/ecs_test"
"$out/ecs_test"

# Exercise the production queue, drained stop and next-Pre delivery/cancellation bodies.
python3 - "$here/../abilities.cpp" "$out/events_under_test.h" <<'PYCODE'
from pathlib import Path
import sys
s = Path(sys.argv[1]).read_text()
queue = s[s.index("bool push_event("):s.index("KilnAbilityEvent new_event(")]
delivery = s[s.index("    // collect events\n"):s.index("\nvoid KILN_CALL on_world(")]
stop = s[s.index("void KILN_CALL on_world("):s.index("// ------------------------------------------------------------------------------------------- table")]
Path(sys.argv[2]).write_text(queue + "\nvoid deliver(uintptr_t world) {\n" + delivery + stop)
PYCODE
g++ "${flags[@]}" -I"$out" "$here/events_test.cpp" -o "$out/events_test"
"$out/events_test"

# program room (since 0.2.0-dev.33.40): the world's list made longer, on memory laid out as the game's, with engine.cpp's own
# map code and a create, a destroy and a find that do what the game's do
g++ "${flags[@]}" -I"$here/../../content/tests/host" -Wno-unused-parameter -Wno-unused-function -ffunction-sections -fdata-sections \
    "$here/program_grow_test.cpp" -Wl,--gc-sections -o "$out/program_grow_test"
"$out/program_grow_test"
# end program room

# #108: the program lifecycle across world changes (add_program, refresh_programs, check_programs_ready, on_world)
# against a fake ImpactRegistry: the same registry address again, another one, a stop that is never seen. Twice: with
# ASan/UBSan, and with TSan for the stop on the destroying thread against the tick thread's registrations.
python3 - "$here/../abilities.cpp" "$out/programs_under_test.h" <<'PYCODE'
from pathlib import Path
import sys
s = Path(sys.argv[1]).read_text()
programs = s[s.index("// ---- programs ----"):s.index("// ------------------------------------------------------------------------------------------- Pre")]
ready = s[s.index("void check_programs_ready()"):s.index("\nvoid expire()")]
stop = s[s.index("void KILN_CALL on_world("):s.index("// ------------------------------------------------------------------------------------------- table")]
pre = s[s.index("void programs_pre()"):s.index("\nvoid KILN_CALL on_pre(")]
error = s[s.index("void put_error("):s.index("// INT3 (G12's seam)")]
register = s[s.index("KilnResult KILN_CALL t_program_register("):s.index("KilnResult KILN_CALL t_program_refresh(")]
Path(sys.argv[2]).write_text(programs + "\n" + ready + "\n" + pre + "\n" + stop + "\n" + error + register)
PYCODE
g++ "${flags[@]}" -I"$out" "$here/programs_test.cpp" "$here/../verify.cpp" -o "$out/programs_test"
"$out/programs_test"
g++ "${tsan[@]}" -I"$out" "$here/programs_test.cpp" "$here/../verify.cpp" -o "$out/programs_test_tsan"
TSAN_OPTIONS=halt_on_error=1 "$out/programs_test_tsan"
