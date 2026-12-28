#!/usr/bin/env bash
# SPDX-License-Identifier: MIT
# The breeze on swinging lines: the core with a line in the game's step (line_wind_test.cpp), then the service in one made-up client
# (line_wind_service_test.cpp), one process per scenario. run.sh runs this too. `line_wind_test.sh bench` measures what a frame costs.
set -euo pipefail
here=$(cd "$(dirname "$0")" && pwd)
abi=$here/../../../core/abi
out=${KILN_OUT:-$here/../../../build}/visuals-tests/line-wind
mkdir -p "$out"
cxx=${CXX:-$(command -v g++ || command -v clang++)}
# how much a wind of 1 is, out of the cook: the one place that says it
per_second=$(sed -n 's/^WIND_PER_SECOND = \([0-9.]*\).*/\1/p' "$here/../../../../tools/modelcook/cook/chains.py")
[[ $per_second =~ ^[0-9]*\.[0-9]+$ ]] || { echo "tools/modelcook/cook/chains.py: no WIND_PER_SECOND"; exit 1; }
flags=(-std=c++20 -Wall -Wextra -Werror -pthread -DWIND_PER_SECOND="$per_second" -I"$out" -I"$abi" -I"$here/..")

if [[ ${1:-} == bench ]]; then
    "$cxx" "${flags[@]}" -O2 "$here/line_wind_test.cpp" -o "$out/bench"
    "$out/bench" bench
    exit
fi

flags+=(-O1 -g -fsanitize=address,undefined -fno-sanitize-recover=undefined)
"$cxx" "${flags[@]}" "$here/line_wind_test.cpp" -o "$out/core"
"$out/core"

# The newest client build's offsets, as sigdb has them.
python3 -I - "$here/../../../../sigdb/builds/client" > "$out/chain_offsets.inc" <<'PY'
import json, pathlib, sys
builds = [json.loads(p.read_text()) for p in pathlib.Path(sys.argv[1]).glob("*.json")]
constants = max(builds, key=lambda b: int(b.get("steam_build") or 0))["constants"]
for name, value in sorted(constants.items()):
    if name.startswith("models/") or name == "visuals/inst.transform":
        print(f'    {{"{name}", {int(str(value), 0)}}},')
PY
"$cxx" "${flags[@]}" "$here/line_wind_service_test.cpp" "$here/../line_wind.cpp" -o "$out/service"
for scenario in none late early unknown_build lost_offset held server no_assets old_assets no_direction fault \
                no_direct no_queued refused stale_notice quit_direction quit_install quit_draw; do
    "$out/service" "$scenario"
done
