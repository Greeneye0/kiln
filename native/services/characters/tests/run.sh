#!/usr/bin/env bash
# SPDX-License-Identifier: MIT
set -euo pipefail
here=$(cd "$(dirname "$0")" && pwd)
out=${KILN_OUT:?set KILN_OUT}/server-characters-host
mkdir -p "$out"
flags=(-std=c++20 -O1 -g -pthread -Wall -Wextra -Werror -fsanitize=address,undefined -fno-sanitize-recover=all)
g++ "${flags[@]}" -I"$here/../../../core/abi" "$here/server_transport_test.cpp" "$here/../server_transport.cpp" -o "$out/transport"
# kiln::RawHook intentionally retains each continuation until process exit (kiln_hook.hpp).
ASAN_OPTIONS=detect_leaks=0 "$out/transport"
