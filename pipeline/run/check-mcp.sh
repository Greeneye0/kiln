#!/usr/bin/env bash
# The MCP data (docs/kiln/modding/mcp.md): the shipped kiln loads the shipped file without a network and answers from it.
set -euo pipefail
source pipeline/run/runtime-version.sh
kiln=$PIPE_IN/release/sdk/kiln data=("$PIPE_IN"/release/sdk/kiln-mcp-data-*.zip)
name=${data[0]##*/kiln-mcp-data-} name=${name%.zip}   # a test build's data has its own number: 1.0.0-beta.2
[[ ${#data[@]} == 1 && ( $name == "$version" || $name =~ ^"$version"-beta\.[1-9][0-9]*$ ) ]] || { echo "one file of data for $version is needed, there are: ${data[*]##*/}"; exit 1; }
t=$("$kiln" mcp --offline --data "${data[0]}" call kiln_versions)
grep -qF "Kiln $name" <<<"$t" || { echo "kiln_versions does not name $name: $t"; exit 1; }
"$kiln" mcp --offline --data "${data[0]}" call kiln_api '{"name": "Mod"}' >/dev/null
