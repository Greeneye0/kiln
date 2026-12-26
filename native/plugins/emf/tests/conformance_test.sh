#!/usr/bin/env bash
# EMF's own API cases as conformance checks of kiln-emf (conformance/, kiln#215), first half: chat, markers, buffs, map,
# attributes and levels, settings, teleport, command senders and component changes.
set -euo pipefail
. "$(cd "$(dirname "$0")" && pwd)/common.sh"
# EMF's own API cases as conformance checks of kiln-emf (conformance/, kiln#215): doctest, the production adapters
# (api_game.cpp, commands.cpp, api_v40.cpp) over fake services, one binary per conformance/test_*.cpp and one shared
# doctest main. A case tagged [differs] asserts what Kiln does where EMF does something else; [differs?] is a
# difference nobody has decided yet (the case asserts what kiln-emf does today).
conf_flags=(-std=c++20 -O1 -g -Wall -Wextra -fsanitize=address,undefined -pthread -ffunction-sections -fdata-sections)
conf_inc=(-I"$here/host" -I"$here/../include" -I"$here/../src" -I"$here/../../../core/abi" -I"$here/../../../services/players"
    -I"$here/../lua/third_party/doctest")
par doctest_main g++ "${conf_flags[@]}" "${conf_inc[@]}" -c "$here/conformance/doctest_main.cpp" -o "$out/conformance_doctest_main.o"
# the portable string helpers (src/util_text.cpp; the rest of util.cpp is Win32), compiled on their own
par util_text g++ "${conf_flags[@]}" "${conf_inc[@]}" -c "$here/../src/util_text.cpp" -o "$out/conformance_util_text.o"
tsan_flags=(-std=c++20 -O1 -g -Wall -Wextra -fsanitize=thread -pthread -ffunction-sections -fdata-sections)
par tsan_doctest_main g++ "${tsan_flags[@]}" "${conf_inc[@]}" -c "$here/conformance/doctest_main.cpp" -o "$out/tsan_doctest_main.o"
par tsan_util_text g++ "${tsan_flags[@]}" "${conf_inc[@]}" -c "$here/../src/util_text.cpp" -o "$out/tsan_util_text.o"
par_wait
conf() {  # conf <name> <extra sources...>
    local name=$1
    shift
    g++ "${conf_flags[@]}" "${conf_inc[@]}" "$here/conformance/$name.cpp" "$@" "$out/conformance_doctest_main.o" \
        -Wl,--gc-sections -o "$out/conformance_$name"
    "$out/conformance_$name"
}
par test_api_chat conf test_api_chat "$here/../src/v26_model.cpp"
par test_api_chat_game conf test_api_chat_game "$here/../src/v26_model.cpp" "$out/conformance_util_text.o"
par test_api_chat_on_chat conf test_api_chat_on_chat "$here/../src/commands.cpp" "$out/conformance_util_text.o"
par test_api_chat_v40 conf test_api_chat_v40 "$here/../src/api_v40.cpp"
par test_api_chat_helpers conf test_api_chat_helpers "$here/../src/api_game.cpp" "$here/../src/commands.cpp" "$here/../src/api_v40.cpp" \
    "$here/../src/v26_model.cpp" "$out/conformance_util_text.o"
# the v33 markers, v32 buffs and v34 map cases: the adapters are linked and called through fill_<area>() (fill_v40 for
# world_to_screen) over fake kiln.markers, kiln.playerstate / kiln.abilities / kiln.spawn and kiln.map / kiln.ui
par test_api_markers conf test_api_markers "$here/../src/api_markers.cpp" "$here/../src/api_v40.cpp"
par test_api_buffs conf test_api_buffs "$here/../src/buffs_model.cpp" "$here/../src/api_buffs.cpp" "$out/conformance_util_text.o"
par test_api_map conf test_api_map "$here/../src/api_map.cpp"
# the v18 attribute, v22 level and damage cases: api_attributes.cpp and api_level.cpp through fill_attributes() /
# fill_level(), damage through api_game.cpp's fill_game(), over fake kiln.combat and kiln.progression
par test_api_attributes conf test_api_attributes "$here/../src/api_attributes.cpp" "$here/../src/api_level.cpp" "$here/../src/api_game.cpp" \
    "$here/../src/v26_model.cpp" "$out/conformance_util_text.o"
# the v13 settings cases: settings.cpp through fill_settings() over temporary ini and schema files (the Win32 gmtime_s
# becomes gmtime_r; the production file has one unused helper, set_in)
par test_api_settings conf test_api_settings "-Dgmtime_s(t,s)=gmtime_r(s,t)" -I"$here/../../../third_party" -Wno-unused-function \
    "$here/../src/settings.cpp" "$out/conformance_util_text.o"
t_settings_service() {
# kiln.emf.settings v1 (src/settings_service.h, kiln-emf's private table for Kiln.Ui): settings.cpp through the table over
# temporary ini files, a fake session() for the hosted-world lock. Under ASan and UBSan, then under TSan for the threads case
# (TSan needs no address randomization on some kernels: setarch -R when the tool is there)
g++ "${conf_flags[@]}" "${conf_inc[@]}" "-Dgmtime_s(t,s)=gmtime_r(s,t)" -Wno-unused-function -I"$here/../../../third_party"     "$here/settings_service_test.cpp" "$here/../src/settings.cpp" "$out/conformance_util_text.o" "$out/conformance_doctest_main.o"     -Wl,--gc-sections -o "$out/settings_service_test"
"$out/settings_service_test"
}
par settings_service t_settings_service
t_settings_service_tsan() {
g++ "${tsan_flags[@]}" "${conf_inc[@]}" "-Dgmtime_s(t,s)=gmtime_r(s,t)" -Wno-unused-function -I"$here/../../../third_party"     "$here/settings_service_test.cpp" "$here/../src/settings.cpp" "$out/tsan_util_text.o" "$out/tsan_doctest_main.o"     -Wl,--gc-sections -o "$out/settings_service_test_tsan"
if command -v setarch >/dev/null; then setarch "$(uname -m)" -R "$out/settings_service_test_tsan"; else "$out/settings_service_test_tsan"; fi
}
par settings_service_tsan t_settings_service_tsan
# the v20 teleport cases: api_game.cpp's teleport through fill_game() over a fake kiln.world
par test_api_teleport conf test_api_teleport "$here/../src/api_game.cpp" "$here/../src/v26_model.cpp" "$out/conformance_util_text.o"
# the v15 command_sender cases: commands.cpp's chat and commands.txt paths over a fake kiln.chat
par test_api_sender conf test_api_sender "$here/../src/commands.cpp" "$out/conformance_util_text.o"
# the v23 change_component cases: api_components.cpp and the request queue of v26_model.cpp through fill_components()
# over a fake kiln.world
par test_api_components conf test_api_components "$here/../src/api_components.cpp" "$here/../src/v26_model.cpp" "$out/conformance_util_text.o"
par_wait
