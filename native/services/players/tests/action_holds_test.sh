#!/usr/bin/env bash
set -euo pipefail
cd "$(dirname "$0")"
tmp=$(mktemp)
trap 'rm -f "$tmp"' EXIT
"${CXX:-c++}" -std=c++20 -Wall -Wextra -Werror action_holds_test.cpp -o "$tmp"
"$tmp"
echo "action holds checks passed"
