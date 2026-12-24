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
# the pass (pass.cpp) over a fake Vulkan driver: which images it draws on (KR-JPQD). Its shaders are #embed'ed, which older compilers on
# some runners do not know, so their bytes are written out for this compile.
python3 -I - "$here/.." "$out/pass_src" <<'PY'
import pathlib, re, sys
src, out = map(pathlib.Path, sys.argv[1:])
out.mkdir(parents=True, exist_ok=True)
for name in ("pass.cpp", "chain.cpp"):
    text = (src / name).read_text()
    (out / name).write_text(re.sub(r'#embed "([^"]+)"', lambda m: ",".join(map(str, (src / m[1]).read_bytes())), text))
PY
g++ -std=c++2b -O1 -g -Wall -Wextra -Wno-missing-field-initializers -fsanitize=address,undefined -fno-sanitize-recover=undefined -pthread \
    -I"$here/../../../core/abi" -I"$here/../../../third_party/imgui/vulkan-headers/include" -I"$here/.." \
    "$here/test_pass.cpp" "$out/pass_src/pass.cpp" "$out/pass_src/chain.cpp" "$here/../core.cpp" "$here/../backdrop.cpp" "$here/../exposure.cpp" -o "$out/test_pass_asan"
"$out/test_pass_asan"
