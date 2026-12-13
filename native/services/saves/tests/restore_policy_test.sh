#!/usr/bin/env bash
# SPDX-License-Identifier: MIT
# Native staged restore on synthetic files only.
set -euo pipefail
here=$(cd "$(dirname "$0")" && pwd)
tmp=$(mktemp -d)
trap 'rm -rf "$tmp"' EXIT
"${CXX:-c++}" -std=c++20 -Wall -Wextra -Werror -O1 -g0 -fsanitize=address,undefined -fno-sanitize-recover=undefined \
    "$here/restore_policy_test.cpp" -o "$tmp/test"
(cd "$tmp" && ./test)
