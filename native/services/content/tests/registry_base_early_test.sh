#!/usr/bin/env bash
# SPDX-License-Identifier: MIT
# kiln.content registry stage: B3 early background base-cache reader and lock-free decode progress
# counter tests on the host under ASan/UBSan and ThreadSanitizer.
set -euo pipefail
here=$(cd "$(dirname "$0")" && pwd)
repo=$(cd "$here/../../../.." && pwd)
: "${KILN_OUT:?set KILN_OUT to the build directory}"
out=$KILN_OUT/content-tests
mkdir -p "$out"
. "$here/../../../core/tests/par.sh"  # the two builds side by side

r=$here/../registry
python3 -I "$repo/native/cmake/base_fingerprint.py" "$repo" "$out/generated/kiln_base_fingerprint.h"

srcs=("$here/registry_base_early_test.cpp" "$here/registry_model_fakes.cpp" "$r/base_early.cpp" "$r/base_parts.cpp"
      "$r/declared.cpp" "$r/model.cpp" "$r/regmap.cpp" "$r/ir.cpp" "$r/compose.cpp" "$r/formulas.cpp" "$here/../gear.cpp")

compile() {
  local tag="$1" san="$2"
  echo "== registry-base-early-test ($tag)"
  local odir="$out/objs-b3-$tag"
  mkdir -p "$odir"
  local cflags=(-std=c++20 -pthread -O1 -g -Wall -Wextra -Wno-unused-function -Wno-missing-field-initializers -D__fastcall=
                -ffunction-sections -fdata-sections -fsanitize=$san -I"$here/host"
                -I"$here/../../../core/abi" -I"$here/../../../third_party")
  local src
  for src in "${srcs[@]}"; do
    local obj="$odir/$(basename "$src" .cpp).o"
    local gen=()  # base_parts.cpp alone reads the generated header, whose folder differs from run to run: the rest is shared
    [[ $src != */base_parts.cpp ]] || gen=(-I"$out/generated")
    par "$tag-${obj##*/}" g++ "${gen[@]}" "${cflags[@]}" -c "$src" -o "$obj"
  done
}

link_and_run() {
  local tag=$1 san=$2 src objs=()
  for src in "${srcs[@]}"; do objs+=("$out/objs-b3-$tag/$(basename "$src" .cpp).o"); done
  g++ -pthread -fsanitize=$san -Wl,--gc-sections "${objs[@]}" -o "$out/registry-base-early-test-$tag"
  if [[ "$tag" == asan ]]; then
    ASAN_OPTIONS=detect_leaks=0 "$out/registry-base-early-test-$tag"
  else
    "$out/registry-base-early-test-$tag"
  fi
}

# One set of compiler slots across both sanitizers, also without the pipeline's compiler wrapper.
compile asan "address,undefined"
compile tsan "thread"
par_wait
par asan link_and_run asan "address,undefined"
par tsan link_and_run tsan "thread"
par_wait
