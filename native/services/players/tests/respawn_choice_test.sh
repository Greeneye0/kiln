#!/usr/bin/env bash
# SPDX-License-Identifier: MIT
# players.preferred_altar (dev.33 api-movement Q2): the offline type/program records always, the write-site signature on
# static, read-only copies of the baseline executables when they are present (never launched):
#   native/services/players/tests/respawn_choice_test.sh
# KILN_SERVER_EXE / KILN_CLIENT_EXE override the shared caches (sfi/out/binaries, synced to the runners as game-exes).
set -euo pipefail
here=$(cd "$(dirname "$0")" && pwd)
bins=/mnt/Dongus/kiln-wave/sfi/out/binaries
server=${KILN_SERVER_EXE:-$bins/server-27235125/enshrouded_server.exe}
client=${KILN_CLIENT_EXE:-$bins/client-27234833/enshrouded.exe}
args=()
[[ -f $server ]] && args+=(--server "$server")
[[ -f $client ]] && args+=(--client "$client")
if [[ ${KILN_REQUIRE_EXES:-0} == 1 && ${#args[@]} -ne 4 ]]; then
  echo "respawn_choice_test: KILN_REQUIRE_EXES=1 but a baseline executable is missing ($server, $client)" >&2
  exit 2
fi
python3 -I "$here/respawn_choice_sigdb_test.py" "${args[@]}"
