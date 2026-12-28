#!/usr/bin/env bash
# SPDX-License-Identifier: MIT
# Furniture that holds items in the game's save: the records (bytes only) and what the hooks do, on the host; no Wine or game.
# With KILN_SERVER_EXE or KILN_CLIENT_EXE also the places in the game's code (furniture_save_sigdb_test.py).
set -euo pipefail
here=$(cd "$(dirname "$0")" && pwd)
out=${KILN_OUT:-$here/../../../build}/saves-host-tests
mkdir -p "$out"
for san in address,undefined thread; do
    [ "$san" = thread ] && tests=(furniture_hooks_test) || tests=(furniture_record_test furniture_hooks_test)
    for t in "${tests[@]}"; do
        g++ -std=c++20 -O1 -g -pthread "-fsanitize=$san" -fno-sanitize-recover=all -Wall -Wextra -Werror "$here/$t.cpp" -o "$out/$t-${san%%,*}"
        "$out/$t-${san%%,*}"
    done
done
images=()
if [[ -n ${KILN_SERVER_EXE:-} ]]; then images+=(--server "$KILN_SERVER_EXE"); fi
if [[ -n ${KILN_CLIENT_EXE:-} ]]; then images+=(--client "$KILN_CLIENT_EXE"); fi
if ((${#images[@]})); then python3 -I "$here/furniture_save_sigdb_test.py" "${images[@]}"; fi
