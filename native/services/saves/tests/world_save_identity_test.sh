#!/usr/bin/env bash
# SPDX-License-Identifier: MIT
# Match save timestamps using synthetic headers only.
set -euo pipefail
here=$(cd "$(dirname "$0")" && pwd)
tmp=$(mktemp -d)
trap 'rm -rf "$tmp"' EXIT
sed -n -e '/^bool read_header(/,/^}/p' -e '/^bool zero16(/,/^}/p' -e '/^std::filesystem::path steam_dir_for(/,/^}/p' \
    -e '/^void deduplicate_steam_dirs(/,/^}/p' -e '/^std::filesystem::path world_file_for(/,/^}/p' \
    -e '/^void on_load_observe(/,/^}/p' \
    "$here/../saves.cpp" > "$tmp/load.inc"
"${CXX:-c++}" -std=c++20 -Wall -Wextra -Werror -I"$tmp" -I"$here/../../../core/abi" \
    "$here/world_save_identity_test.cpp" -o "$tmp/test"
(cd "$tmp" && ./test)
echo "world save identity checks passed"
