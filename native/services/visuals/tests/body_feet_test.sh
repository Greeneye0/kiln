#!/usr/bin/env bash
# SPDX-License-Identifier: MIT
# The soles of a body with a shape against the ground (body_feet_test.cpp), under ASan+UBSan and TSan; run.sh runs this too.
set -euo pipefail
here=$(cd "$(dirname "$0")" && pwd)
abi=$here/../../../core/abi
out=${KILN_OUT:-$here/../../../build}/visuals-tests/feet
mkdir -p "$out"
cxx=${CXX:-$(command -v g++ || command -v clang++)}
flags=(-std=c++20 -O1 -g -Wall -Wextra -Werror -pthread -I"$abi" -I"$here/.." "$here/body_feet_test.cpp" "$here/../body_scale.cpp")
"$cxx" "${flags[@]}" -fsanitize=address,undefined -fno-sanitize-recover=undefined -o "$out/feet-asan" & asan=$!
"$cxx" "${flags[@]}" -fsanitize=thread -o "$out/feet-tsan"
wait "$asan"
rc=0
for test in soles slopes others in_and_out missing refused; do "$out/feet-asan" "$test" || rc=1; done
"$out/feet-tsan" threads || rc=1
exit "$rc"
