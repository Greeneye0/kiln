#!/usr/bin/env bash
# SPDX-License-Identifier: MIT
# The window of one load for what must exist before the game reads its placed things.
set -euo pipefail
here=$(cd "$(dirname "$0")" && pwd)
tmp=$(mktemp -d)
trap 'rm -rf "$tmp"' EXIT
"${CXX:-c++}" -std=c++20 -Wall -Wextra -Werror -pthread "$here/loading_window_test.cpp" -o "$tmp/test"
"$tmp/test"
echo "loading window checks passed"
