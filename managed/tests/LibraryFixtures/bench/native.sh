#!/usr/bin/env bash
# SPDX-License-Identifier: MIT
# Run as one tools/run exec job. All builds use the same compiler and fixture.
set -euo pipefail
here=$(cd "$(dirname "$0")" && pwd)
cd "$here/../../../.."
out=${1:?"native.sh <fresh absolute results directory> [--actions|--callers] [--smoke|--precision]"}
shift
mkdir "$out"
base=e1a133f43bcaa30c1dd9eb788cc51f239dc973da
work=$(mktemp -d "${KILN_OUT:?}/measure.XXXXXX")
trap 'rm -rf -- "$work"' EXIT
cxx=${CXX:-$(command -v clang++ || command -v g++)}
flags=(-std=c++20 -O2 -DNDEBUG -DKILN_LIBRARY_MEASURE -Wall -Wextra -Werror -pthread -Wl,--wrap=pthread_mutex_lock)
mode=native
reference=()
if [[ ${1:-} == --actions ]]; then
    shift
    mode=actions
    flags+=(-DKILN_BENCH_ACTION_CONTROLS)
    export KILN_MEASURE_ACTIONS=1
elif [[ ${1:-} == --callers ]]; then
    shift
    mode=callers
    # The released baseline has no community rights. Compare with the last
    # private implementation that scanned its full caller list at each entry.
    base=543e0c886ee4e7083a032f0fa8087ad0ad534181
    reference+=(-DKILN_BENCH_CANDIDATE)
    flags+=(-DKILN_BENCH_CALLERS)
fi
git archive "$base" native/core/src native/core/abi native/third_party | tar -xf - -C "$work"
{
    echo "$base"
    git rev-parse HEAD
    "$cxx" --version
    echo "${flags[*]} (reference ${reference[*]} / candidate -DKILN_BENCH_CANDIDATE)"
    grep -m1 'model name' /proc/cpuinfo
    sha256sum native/core/tests/gate_functions_bench.cpp native/core/tests/community_{bench,costs,action_controls}.inc "$here"/{native.sh,measure.py}
} >"$out/machine.txt"
compile() {
    local src=$1 name=$2
    shift 2
    "$cxx" "${flags[@]}" "$@" -I"$src/core/abi" -I"$src/core/src" -I"$src/third_party" \
        native/core/tests/gate_functions_bench.cpp "$src/core/src/services/game_functions_core.cpp" -o "$work/$name"
    sha256sum "$src/core/src/services/game_functions_core.cpp" "$work/$name" >>"$out/machine.txt"
}
compile "$work/native" baseline "${reference[@]}"
compile native candidate -DKILN_BENCH_CANDIDATE
python3 "$here/measure.py" "$mode" "$out" "$work/baseline" "$work/candidate" "$@"
