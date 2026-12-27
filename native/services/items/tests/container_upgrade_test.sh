#!/usr/bin/env bash
# SPDX-License-Identifier: MIT
# Storage upgrades of mods' containers with host fakes; no game, Windows runtime or Wine.
set -euo pipefail
here=$(cd "$(dirname "$0")" && pwd)
out=${KILN_OUT:?set KILN_OUT}/items-host-tests
mkdir -p "$out"
g++ -std=c++20 -O1 -g -pthread -Wall -Wextra -Wno-unused-function -Wno-unused-parameter -Wno-missing-field-initializers \
    -fsanitize=address,undefined -fno-sanitize-recover=all -D__fastcall= '-D__except(...)=catch(...)' \
    -I"$here/../../content/tests/host" -I"$here/../../../core/abi" -ffunction-sections -fdata-sections \
    "$here/container_upgrade_test.cpp" -Wl,--gc-sections -o "$out/container_upgrade_test"
ASAN_OPTIONS=detect_leaks=0 "$out/container_upgrade_test"
