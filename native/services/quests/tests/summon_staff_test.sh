#!/usr/bin/env bash
set -euo pipefail
here=$(cd "$(dirname "$0")" && pwd)
out=${KILN_OUT:-/tmp/kiln-quests-tests}/quests-staff
mkdir -p "$out"
${CXX:-g++} -std=c++20 -O1 -g -Wall -Wextra -pthread -fsanitize=address,undefined \
    -I"$here/host" -I"$here/.." -I"$here/../../../core/abi" "$here/summon_staff_test.cpp" -o "$out/summon_staff_test"
ASAN_OPTIONS=detect_leaks=1 "$out/summon_staff_test"
