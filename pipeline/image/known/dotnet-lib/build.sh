#!/bin/bash
# SPDX-License-Identifier: MIT
# Known step: a .NET library, by the SDK alone (no package from outside)
set -euo pipefail
cd "$(dirname "$0")"
mkdir "$TMPDIR/p"
cp Known.csproj Known.cs "$TMPDIR/p/"
cd "$TMPDIR/p"
dotnet build Known.csproj -c Release -o "$TMPDIR/o"
cp "$TMPDIR/o/Known.dll" "$TMPDIR/o/Known.pdb" "$TMPDIR/o/Known.deps.json" "$PIPE_OUT/"
