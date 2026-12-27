#!/usr/bin/env bash
# The mod API still has everything the last release had: tools/release/apicompat.sh on the one managed build and the package
# of the last release (step api-baseline). Exit 0: nothing broke, 1: BREAK lines, 2: it could not run.
set -euo pipefail
. pipeline/run/dotnet-env.sh
export KILN_OUT=$TMPDIR/out
built=$PIPE_DEP/managed-check stage=$TMPDIR/stage
version=$(sed -nE 's/^APICOMPAT_VERSION=([0-9.]+).*/\1/p' tools/release/apicompat.sh)
tool=$(basename "$PIPE_DEP"/apicompat-tool/*.nupkg .nupkg) wants=microsoft.dotnet.apicompat.tool.$version
[[ $tool == "$wants" ]] || { echo "api-compat: the step apicompat-tool brings $tool, tools/release/apicompat.sh names $wants" >&2; exit 2; }
pipeline/run/tool-package.sh "$PIPE_DEP"/apicompat-tool/*.nupkg "$KILN_OUT/tools/apicompat-$version"
cp -r "$built/bin/ApiCompatReport/release" "$KILN_OUT/tools/apicompat-report"
mkdir "$stage"
cp "$built"/api/Kiln.*.dll "$stage"
rm -f "$stage/Kiln.TestKit.dll"   # a package of its own, not part of Kiln.Api's
exec tools/release/apicompat.sh "$PIPE_DEP"/api-baseline/*.nupkg "$stage"
