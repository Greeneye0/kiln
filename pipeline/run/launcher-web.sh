#!/usr/bin/env bash
# SPDX-License-Identifier: MIT
# Build both distributions once for both systems. Check the pages before Tauri compresses them.
. pipeline/run/runtime-env.sh
python3 "$src/pipeline/run/bun-packages.py" install "$src/launcher" "$PIPE_DEP/fetch-launcher-bun/bun.tar"
cd "$src/launcher"
for kind in direct nexus; do
  if [[ $kind == nexus ]]; then export KILN_NEXUS_BUILD=1; want=absent
  else export KILN_NEXUS_BUILD=0; want=present; fi
  bun run build:web
  [[ -s dist/index.html ]] || { echo "launcher-web: no dist/index.html after the build" >&2; exit 1; }
  python3 -I "$src/tools/release/lib/release.py" frontend dist "--$want"
  mv dist "$PIPE_OUT/$kind"
done
