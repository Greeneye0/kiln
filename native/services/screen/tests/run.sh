#!/usr/bin/env bash
# Builds and runs kiln.screen's host tests: the effect list, the frame slots, the backdrop's requests and its exposure levelling, no game, no GPU, no Wine. On a GPU: build.sh, then test_gpu.py.
set -euo pipefail
here=$(cd "$(dirname "$0")" && pwd)
: "${KILN_OUT:=$here/../../../build}"
out=$KILN_OUT/screen-host-test
mkdir -p "$out"
g++ -std=c++20 -O1 -g -Wall -Wextra -fsanitize=address,undefined -pthread -I"$here/../../../core/abi" -I"$here/.." "$here/test_core.cpp" "$here/../core.cpp" -o "$out/test_core_asan"
"$out/test_core_asan"
g++ -std=c++20 -O1 -g -Wall -Wextra -fsanitize=thread -pthread -I"$here/../../../core/abi" -I"$here/.." "$here/test_core.cpp" "$here/../core.cpp" -o "$out/test_core_tsan"
"$out/test_core_tsan" | tail -1
# the pass's frames in flight: which frame slot a present records into (frames.h)
g++ -std=c++20 -O1 -g -Wall -Wextra -fsanitize=address,undefined -pthread -I"$here/.." "$here/test_frames.cpp" -o "$out/test_frames_asan"
"$out/test_frames_asan"
# the backdrop's request list and fades (backdrop.cpp)
g++ -std=c++20 -O1 -g -Wall -Wextra -fsanitize=address,undefined -pthread -I"$here/../../../core/abi" -I"$here/.." "$here/test_backdrop.cpp" "$here/../backdrop.cpp" "$here/../core.cpp" -o "$out/test_backdrop_asan"
"$out/test_backdrop_asan"
g++ -std=c++20 -O1 -g -Wall -Wextra -fsanitize=thread -pthread -I"$here/../../../core/abi" -I"$here/.." "$here/test_backdrop.cpp" "$here/../backdrop.cpp" "$here/../core.cpp" -o "$out/test_backdrop_tsan"
"$out/test_backdrop_tsan" | tail -1
# the blurred backdrop's exposure levelling (exposure.cpp)
g++ -std=c++20 -O1 -g -Wall -Wextra -fsanitize=address,undefined -pthread -I"$here/../../../core/abi" -I"$here/.." "$here/test_exposure.cpp" "$here/../exposure.cpp" -o "$out/test_exposure_asan"
"$out/test_exposure_asan"
g++ -std=c++20 -O1 -g -Wall -Wextra -fsanitize=thread -pthread -I"$here/../../../core/abi" -I"$here/.." "$here/test_exposure.cpp" "$here/../exposure.cpp" -o "$out/test_exposure_tsan"
"$out/test_exposure_tsan" | tail -1
