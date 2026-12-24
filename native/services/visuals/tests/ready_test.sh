#!/usr/bin/env bash
# SPDX-License-Identifier: MIT
# The whole kiln.visuals service in a game's start order (ready_test.cpp), under ASan+UBSan; run.sh runs this too.
# Every source of the service but seh.cpp is built as it is, with stubs/windows.h and the SEH keywords as C++ ones.
set -euo pipefail
here=$(cd "$(dirname "$0")" && pwd)
abi=$here/../../../core/abi
out=${KILN_OUT:-$here/../../../build}/visuals-tests/ready
mkdir -p "$out"
cxx=${CXX:-$(command -v g++ || command -v clang++)}

flags=(-std=c++20 -O1 -g -Wall -Wextra -pthread -fsanitize=address,undefined -fno-sanitize-recover=undefined
       '-D__try=try' '-D__except(...)=catch (...)' -D__fastcall= -I"$here/stubs" -I"$abi" -I"$here/..")
sources=()
for name in visuals visuals_core model_ref creature_attachments body_scale body_physics body_attach creature_model; do
    sources+=("$here/../$name.cpp")
done
"$cxx" "${flags[@]}" "$here/ready_test.cpp" "${sources[@]}" -o "$out/ready-test"
for scenario in late early fault held symbols reorder midway server; do
    "$out/ready-test" "$scenario"
done
