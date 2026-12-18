#!/usr/bin/env bash
# SPDX-License-Identifier: MIT
set -euo pipefail
here=$(cd "$(dirname "$0")" && pwd)
out=${KILN_OUT:?set KILN_OUT}/server-characters-host
mkdir -p "$out"
# The transport must know the result format of every qualified server even on hosts without archived binaries.
python3 -I "$here/server_characters_sigdb_test.py"
# The character editor's body anchors (colours, scale, retarget selection) on every measured client and server; a build
# whose exe is not on this host is skipped.
python3 -I "$here/character_body_sigdb_test.py"
# The character creator, barber and barber change anchors (every measured build present on the host; offline records always).
python3 -I "$here/character_editor_sigdb_test.py"
flags=(-std=c++20 -O1 -g -pthread -Wall -Wextra -Werror -fsanitize=address,undefined -fno-sanitize-recover=all)
g++ "${flags[@]}" -I"$here/../../../core/abi" "$here/server_transport_test.cpp" "$here/../server_transport.cpp" -o "$out/transport"
# kiln::RawHook intentionally retains each continuation until process exit (kiln_hook.hpp).
ASAN_OPTIONS=detect_leaks=0 "$out/transport"
