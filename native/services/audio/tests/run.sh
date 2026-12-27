#!/usr/bin/env bash
# SPDX-License-Identifier: MIT
# Host tests of kiln.audio (the real audio.cpp, the game layer stubbed), with ASan/UBSan:
#   KILN_OUT=<build dir> native/services/audio/tests/run.sh
set -euo pipefail
here=$(cd "$(dirname "$0")" && pwd)
out=${KILN_OUT:?set KILN_OUT}/audio-host-test
mkdir -p "$out"
g++ -std=c++20 -O1 -g -pthread -Wall -Wextra -fsanitize=address,undefined -fno-sanitize-recover=undefined \
    -I"$here/stubs" -I"$here/../../../core/abi" -I"$here/../../../third_party" \
    "$here/retire_test.cpp" "$here/vibration_test.cpp" "$here/game_sounds_test.cpp" -o "$out/retire_test"
"$out/retire_test"
# localAudio's voiceover and narrate Gate actions through the real handlers (v1-gate-media)
g++ -std=c++20 -O1 -g -pthread -Wall -Wextra -fsanitize=address,undefined -fno-sanitize-recover=undefined \
    -I"$here/stubs" -I"$here/../../../core/abi" -I"$here/../../../third_party" \
    "$here/gate_line_test.cpp" "$here/vibration_test.cpp" "$here/game_sounds_test.cpp" -o "$out/gate_line_test"
"$out/gate_line_test"
# voice-over and narration against a model of the game's voice-over manager
g++ -std=c++20 -O1 -g -pthread -Wall -Wextra -fsanitize=address,undefined -fno-sanitize-recover=undefined \
    -I"$here/stubs" -I"$here/../../../core/abi" -I"$here/../../../third_party" \
    "$here/voice_manager_test.cpp" "$here/vibration_test.cpp" "$here/game_sounds_test.cpp" -o "$out/voice_manager_test"
"$out/voice_manager_test"
# the SoundStart probe's window and KILN_AUDIO_PROBE (audio.h)
g++ -std=c++20 -O1 -g -pthread -Wall -Wextra -fsanitize=address,undefined -fno-sanitize-recover=undefined \
    -I"$here/stubs" -I"$here/../../../core/abi" -I"$here/../../../third_party" "$here/probe_window_test.cpp" -o "$out/probe_window_test"
"$out/probe_window_test"
# kiln.audio's own volume fades and the volume read, on an injected fade clock (since 0.2.0-dev.33.28)
g++ -std=c++20 -O1 -g -pthread -Wall -Wextra -fsanitize=address,undefined -fno-sanitize-recover=undefined \
    -I"$here/stubs" -I"$here/../../../core/abi" -I"$here/../../../third_party" \
    "$here/fade_test.cpp" "$here/vibration_test.cpp" "$here/game_sounds_test.cpp" -o "$out/fade_test"
"$out/fade_test"
# Group starts and holds against an independently stepped mixer
g++ -std=c++20 -O1 -g -pthread -Wall -Wextra -fsanitize=address,undefined -fno-sanitize-recover=undefined \
    -I"$here/stubs" -I"$here/../../../core/abi" -I"$here/../../../third_party" \
    "$here/music_test.cpp" "$here/vibration_test.cpp" "$here/game_sounds_test.cpp" -o "$out/music_test"
"$out/music_test"
