#!/usr/bin/env bash
# No public type or member without a summary: the docfx gate of tools/docs-site/build.sh on the one managed build.
# Exit 0: none, 1: the names are listed, 2: the gate could not run.
set -euo pipefail
. pipeline/run/dotnet-env.sh
export KILN_OUT=$TMPDIR/out KILN_DOCS_STAGE=$TMPDIR/stage KILN_DOCS_STRICT=1
tool=$(basename "$PIPE_DEP"/docfx/*.nupkg .nupkg) wants=$(sed -n 's/^version=/docfx./p' tools/docs-site/build.sh)
[[ $tool == "$wants" ]] || { echo "api-docs: the step docfx brings $tool, tools/docs-site/build.sh names $wants" >&2; exit 2; }
pipeline/run/tool-package.sh "$PIPE_DEP"/docfx/*.nupkg "$KILN_OUT/tools/docfx"
# A project that writes no XML (Kiln.Example) cannot be judged; Kiln.Host.dll is there for docfx to resolve.
mkdir "$KILN_DOCS_STAGE"
for x in "$PIPE_DEP"/managed-check/api/Kiln.*.xml; do cp "$x" "${x%.xml}.dll" "$KILN_DOCS_STAGE/"; done
cp "$PIPE_DEP/managed-check/api/Kiln.Host.dll" "$KILN_DOCS_STAGE/"
rc=0
tools/docs-site/build.sh --gate-only >"$TMPDIR/gate.log" 2>&1 || rc=$?
cat "$TMPDIR/gate.log"
((rc == 0)) && exit 0
grep -q '^undocumented: ' "$TMPDIR/gate.log" && exit 1   # the script ends with 1 also when docfx fails
exit 2
