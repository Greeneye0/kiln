#!/usr/bin/env bash
# Every .NET DLL of ours in the runtime zip has an import table that another loader beside the game can walk (tools/package/import_tables.py).
set -euo pipefail
source pipeline/run/runtime-version.sh
python3 -I tools/package/import_tables.py "$PIPE_IN/release/runtime/kiln-runtime-$version.zip"
