#!/usr/bin/env bash
# kiln#271 (0.2.0-dev.33.3): the focused host driver of kiln.ui.input's controller backends: the wired DualSense
# (dualsense.h: devices, reports, slots, the touch feed, the manager over a fake HID transport, kiln_ui_input.h's layout),
# the rules of a DualSense's own input (dinput_pad.h), the adaptive triggers' effects (trigger_mix.h),
# the effects the game requests (game_triggers.h), and the two fixtures it builds on: rumble_mix.h's effects and motors
# (kiln#251) and pad_slots.h's polls (kiln#123).
# No Windows, no controller. Usage: bash native/services/ui/tests/dualsense_test.sh
set -euo pipefail
here=$(cd "$(dirname "$0")" && pwd)
: "${KILN_OUT:=$here/../../../build}"
out=$KILN_OUT/ui-dualsense-test
mkdir -p "$out"
flags=(-pthread -std=c++20 -O1 -g -Wall -Wextra -Werror -fsanitize=address,undefined -fno-sanitize-recover=undefined)
# Compile the production motor pass, effect calls and state writer with fake OS calls and synchronous dispatch.
sed -n -e '/^uint64_t next_change_locked(/,/^}/p' -e '/^void pass() {/,/^}/p' \
       -e '/^KilnResult rumble_play(/,/^}/p' -e '/^KilnResult rumble_stop(/,/^}/p' \
       -e '/^uint32_t rumble_stop_owner(/,/^}/p' -e '/^void rumble_owner_retired(/p' -e '/^void rumble_focus(/,/^}/p' \
       -e '/^void rumble_window_gone(/,/^}/p' -e '/^void rumble_pad_connected(/,/^}/p' -e '/^KilnResult trigger_/,/^}/p' \
       -e '/^uint32_t trigger_stop_owner(/,/^}/p' -e '/^void trigger_world_changed(/,/^}/p' "$here/../rumble.cpp" > "$out/rumble_pass.inc"
sed -n '/^void dualsense_world_changed(/,/^}/p' "$here/../dualsense.cpp" > "$out/dualsense_world.inc"
sed -n '/^void kick() {/,/^}/p' "$here/../rumble.cpp" > "$out/rumble_kick.inc"
sed -n '/^DWORD WINAPI crash_stop(/,/^}/p' "$here/../rumble.cpp" > "$out/rumble_crash.inc"
sed -n '/^KilnResult rumble_state(/,/^}/p' "$here/../rumble.cpp" > "$out/rumble_state.inc"
sed -n '/^constexpr const char\* kWineWhy = /p' "$here/../dualsense.cpp" > "$out/dualsense_wine_why.inc"
sed -n -e '/^void report_backend(/,/^}/p' -e '/^void dualsense_attached(/,/^}/p' "$here/../dualsense.cpp" > "$out/dualsense_attached.inc"
sed -n '/^void dualsense_exit(/,/^}/p' "$here/../dualsense.cpp" > "$out/dualsense_exit.inc"
sed -n '/^KilnResult dualsense_touch_read(/,/^}/p' "$here/../dualsense.cpp" > "$out/dualsense_touch_read.inc"
sed -n '/^void report_rows(/,/^}/p' "$here/../dualsense.cpp" > "$out/dualsense_report_rows.inc"
flags+=(-I"$out")
sed -n '/^    void read_loop() {/,/^    }$/p' "$here/../dualsense.cpp" > "$out/dualsense_reader.inc"
g++ "${flags[@]}" "$here/dualsense_io_test.cpp" -o "$out/dualsense_io_test"
"$out/dualsense_io_test"
g++ "${flags[@]}" -I"$here/../../../core/abi" "$here/dualsense_test.cpp" -o "$out/dualsense_test"
"$out/dualsense_test"
# The production start and scan loop over the real Manager: Wine refusal, and no XInput probe without a wired DualSense.
sed -n '/^bool dualsense_start() {/,/^}/p' "$here/../dualsense.cpp" > "$out/dualsense_start.inc"
sed -n -e '/^void dualsense_after_frame() {/,/^}/p' -e '/^int dualsense_place(/,/^}/p' "$here/../dualsense.cpp" > "$out/dualsense_place.inc"
sed -n '/^DWORD WINAPI scan_thread(void\*) {/,/^}/p' "$here/../dualsense.cpp" > "$out/dualsense_scan.inc"
g++ "${flags[@]}" -I"$here/../../../core/abi" "$here/dualsense_start_test.cpp" -o "$out/dualsense_start_test"
"$out/dualsense_start_test"
g++ "${flags[@]}" -fno-sanitize=all -fsanitize=thread -I"$here/../../../core/abi" "$here/dualsense_test.cpp" \
    -o "$out/dualsense_tsan_test"
"$out/dualsense_tsan_test" >/dev/null
g++ -std=c++20 -O1 -g -Wall -Wextra -fsanitize=address,undefined "$here/rumble_mix_test.cpp" -o "$out/rumble_mix_test"
"$out/rumble_mix_test"
g++ -std=c++20 -O1 -g -Wall -Wextra -Werror -fsanitize=address,undefined "$here/trigger_mix_test.cpp" -o "$out/trigger_mix_test"
"$out/trigger_mix_test"
g++ -std=c++20 -O1 -g -Wall -Wextra -Werror -fsanitize=address,undefined "$here/game_triggers_test.cpp" -o "$out/game_triggers_test"
"$out/game_triggers_test"
g++ -std=c++20 -O1 -g -Wall -Wextra -fsanitize=address,undefined "$here/pad_slots_test.cpp" -o "$out/pad_slots_test"
"$out/pad_slots_test"
g++ -std=c++20 -O1 -g -Wall -Wextra -Werror -fsanitize=address,undefined "$here/dinput_pad_test.cpp" -o "$out/dinput_pad_test"
"$out/dinput_pad_test"
echo "dualsense_test.sh: ok"
