#!/usr/bin/env bash
# SPDX-License-Identifier: MIT
# Run as one tools/run exec job. All builds use the same compiler and fixture.
set -euo pipefail
here=$(cd "$(dirname "$0")" && pwd)
cd "$here/../../../.."
out=${1:?"native.sh <fresh absolute results directory> [--smoke]"}
mkdir "$out"
base=e1a133f43bcaa30c1dd9eb788cc51f239dc973da
work=$(mktemp -d "${KILN_OUT:?}/measure.XXXXXX")
trap 'rm -rf -- "$work"' EXIT
git archive "$base" native/core/src native/core/abi native/third_party | tar -xf - -C "$work"
cxx=${CXX:-$(command -v clang++ || command -v g++)}
flags=(-std=c++20 -O2 -DNDEBUG -DKILN_LIBRARY_MEASURE -Wall -Wextra -Werror -pthread -Wl,--wrap=pthread_mutex_lock)
{
    echo "$base"
    git rev-parse HEAD
    "$cxx" --version
    echo "${flags[*]} (candidate only -DKILN_BENCH_CANDIDATE)"
    grep -m1 'model name' /proc/cpuinfo
    sha256sum native/core/tests/gate_functions_bench.cpp native/core/tests/community_{bench,costs}.inc "$here"/{native.sh,measure.py}
} >"$out/machine.txt"
compile() {
    local src=$1 name=$2
    shift 2
    "$cxx" "${flags[@]}" "$@" -I"$src/core/abi" -I"$src/core/src" -I"$src/third_party" \
        native/core/tests/gate_functions_bench.cpp "$src/core/src/services/game_functions_core.cpp" -o "$work/$name"
    sha256sum "$src/core/src/services/game_functions_core.cpp" "$work/$name" >>"$out/machine.txt"
}
compile "$work/native" baseline
compile native candidate -DKILN_BENCH_CANDIDATE
if [[ ${2:-} == --smoke ]]; then
    for arm in baseline candidate dynamic; do
        program=candidate
        if [[ $arm == baseline ]]; then program=baseline; fi
        KILN_MEASURE_OUT="$out/$arm.tsv" KILN_MEASURE_ARM=$arm "$work/$program" --measure
        wc -l "$out/$arm.tsv"
    done
    python3 "$here/measure.py" --self-test
else
    python3 "$here/measure.py" native "$out" "$work/baseline" "$work/candidate"
fi
