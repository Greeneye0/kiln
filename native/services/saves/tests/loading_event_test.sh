#!/usr/bin/env bash
# SPDX-License-Identifier: MIT
# The load step's LOADING event (KILN_SAVE_EVENT_LOADING): when it is raised, which thread handles it and how long the
# step waits, on the hook's own source with synthetic memory and world files.
set -euo pipefail
here=$(cd "$(dirname "$0")" && pwd)
tmp=$(mktemp -d)
trap 'rm -rf "$tmp"' EXIT
sed -n -e '/^bool read_header(/,/^}/p' -e '/^bool zero16(/,/^}/p' -e '/^std::filesystem::path world_file_for(/,/^}/p' \
    -e '/^struct LoadHeader {/,/^};/p' -e '/^bool new_load_header(/,/^}/p' -e '/^void announce_load(/,/^}/p' \
    -e '/^void on_load_before(/,/^}/p' -e '/^void on_load_observe(/,/^}/p' -e '/^void drop_world(/,/^}/p' \
    -e '/^KilnResult KILN_CALL t_next_event(/,/^}/p' -e '/^KilnResult KILN_CALL t_set_pump(/,/^}/p' \
    -e '/^void ksaves::saving_stopped(/,/^}/p' "$here/../saves.cpp" > "$tmp/load.inc"
"${CXX:-c++}" -std=c++20 -Wall -Wextra -Werror -pthread -I"$tmp" -I"$here/../../../core/abi" \
    "$here/loading_event_test.cpp" -o "$tmp/test"
(cd "$tmp" && ./test)
echo "loading event checks passed"
