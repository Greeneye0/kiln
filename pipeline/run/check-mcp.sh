#!/usr/bin/env bash
# The MCP data (docs/kiln/modding/mcp.md): the shipped kiln loads the shipped file without a network and answers from it.
set -euo pipefail
source pipeline/run/runtime-version.sh
kiln=$PIPE_IN/release/sdk/kiln data=$PIPE_IN/release/sdk/kiln-mcp-data-$version.zip
t=$("$kiln" mcp --offline --data "$data" call kiln_versions)
grep -q "Kiln $version" <<<"$t" || { echo "kiln_versions does not name $version: $t"; exit 1; }
"$kiln" mcp --offline --data "$data" call kiln_api '{"name": "Mod"}' >/dev/null
