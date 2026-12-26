#!/usr/bin/env bash
# SPDX-License-Identifier: MIT
# The launcher's pages (launcher/dist): `bun run build:web`, as Tauri starts it before each compile today. The same files go
# into both kinds of launcher on both systems: nothing in the pages asks for the system or the kind (TAURI_ENV_*), they ask
# the program.
. pipeline/run/runtime-env.sh
python3 "$src/pipeline/run/bun-packages.py" install "$src/launcher" "$PIPE_DEP/fetch-launcher-bun/bun.tar"
cd "$src/launcher"
bun run build:web
[[ -s dist/index.html ]] || { echo "launcher-web: no dist/index.html after the build" >&2; exit 1; }
cp -r dist "$PIPE_OUT/dist"
