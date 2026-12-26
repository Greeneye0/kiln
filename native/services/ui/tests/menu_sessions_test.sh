#!/usr/bin/env bash
# SPDX-License-Identifier: MIT
set -euo pipefail
here=$(cd "$(dirname "$0")" && pwd)
out="${KILN_OUT:-$here/../../../build}/menu-sessions"
mkdir -p "$out"
g++ -std=c++20 -O1 -g -Wall -Wextra -Werror -fsanitize=address,undefined -fno-sanitize-recover=all -pthread \
    -I"$here/stubs" '-D__declspec(x)=' -I"$here/../../../core/abi" -I"$here/.." "$here/menu_sessions_test.cpp" -o "$out/test"
run=$(mktemp -d "$out/state.XXXXXXXX")
test_bin=$(realpath "$out/test")
cd "$run"
secret="menu-private-$RANDOM-$RANDOM"
rc=0
KILN_TEST_SECRET="$secret" "$test_bin" > session.log 2>&1 || rc=$?
if grep -r -a -F -q -- "$secret" .; then
    echo "menu sessions: secret escaped into logs or state" >&2
    exit 1
fi
cat session.log
((rc == 0)) || exit "$rc"
test -s menu-sessions.txt
echo "menu sessions: all run logs and state files free of password"
