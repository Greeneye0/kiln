#!/usr/bin/env bash
# The analyzers' API tables (KilnApis.g.cs) from the one managed build: api-table.sh [--check]   (without it: writes them)
set -euo pipefail
. pipeline/run/dotnet-env.sh
export DOTNET_PROCESSOR_COUNT=$PIPE_CORES KILN_OUT=$TMPDIR/out KILN_MANAGED_BUILD=$PIPE_DEP/managed-check
exec managed/Kiln.Analyzers/tools/gen-apis.sh "$@"
