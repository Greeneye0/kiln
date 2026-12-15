#!/usr/bin/env bash
# SPDX-License-Identifier: MIT
set -euo pipefail
here=$(cd "$(dirname "$0")" && pwd)
tmp=$(mktemp -d)
trap 'rm -rf -- "$tmp"' EXIT
"${CC:-cc}" -std=c11 -O2 -Wall -Wextra -Werror -pedantic -fno-omit-frame-pointer \
    -fsanitize=address,undefined -fno-sanitize-recover=all -no-pie \
    "$here/community_portable_test.c" -o "$tmp/portable"
"$tmp/portable" "$here/../../../schema/fixtures/libraries/portable/values.txt"
