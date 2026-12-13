#!/usr/bin/env bash
# SPDX-License-Identifier: MIT
# Run startup's production restore on temporary worlds, with no game or Wine.
set -euo pipefail
here=$(cd "$(dirname "$0")" && pwd)
tmp=$(mktemp -d)
trap 'rm -rf "$tmp"' EXIT
sed -n -e '/^std::string guid_text(/,/^}/p' -e '/^bool zero16(/,/^}/p' -e '/^bool read_header(/,/^}/p' \
    -e '/^bool copy_atomic(/,/^}/p' -e '/^void apply_staged_restore(/,/^}/p' \
    "$here/../saves.cpp" > "$tmp/start.inc"
"${CXX:-c++}" -std=c++20 -Wall -Wextra -Werror -O0 -g0 -fsanitize=address,undefined -fno-sanitize-recover=undefined \
    -I"$tmp" -I"$here/../../../third_party" "$here/restore_apply_test.cpp" -o "$tmp/test"
(cd "$tmp" && ./test)
