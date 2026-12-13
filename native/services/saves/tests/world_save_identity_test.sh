#!/usr/bin/env bash
# SPDX-License-Identifier: MIT
# Match save timestamps using synthetic headers only.
set -euo pipefail
here=$(cd "$(dirname "$0")" && pwd)
test_bin=$(mktemp)
trap 'rm -f "$test_bin"' EXIT
"${CXX:-c++}" -std=c++20 -Wall -Wextra -Werror "$here/world_save_identity_test.cpp" -o "$test_bin"
"$test_bin"
echo "world save identity checks passed"
