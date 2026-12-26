#!/usr/bin/env bash
# The offline library checker (tools/package/library-check.sh): sdk/library-check/ and its zip match, pass the audits, and work with
# sdk/kiln both in place and unpacked beside a copy of kiln that stands alone.
set -euo pipefail
source pipeline/run/runtime-version.sh
sdk=$PIPE_IN/release/sdk
# the checker is a .NET program: it looks for .NET in DOTNET_ROOT, and a step's environment has none
DOTNET_ROOT=$(dotnet --list-runtimes | sed -n 's|^Microsoft\.NETCore\.App 10\..* \[\(.*\)/shared/Microsoft\.NETCore\.App\]$|\1|p' | tail -1)
[[ -n $DOTNET_ROOT ]] || { echo "no .NET 10 runtime on this machine (dotnet --list-runtimes)"; exit 1; }
export DOTNET_ROOT
bash tools/package/library-check.sh check "$sdk" "$version" --platforms linux-x86_64,windows-x86_64 --max-glibc 2.35
"$sdk/kiln" library checker --verify-bundle
d=$TMPDIR/library-check-standalone
mkdir "$d"
install -m 755 "$sdk/kiln" "$d/kiln"
if "$d/kiln" library checker --verify-bundle >/dev/null 2>&1; then
  echo "standalone kiln without library-check unexpectedly passed"
  exit 1
fi
python3 -I -c 'import os, stat, sys, zipfile
zpath, dest = sys.argv[1], sys.argv[2]
with zipfile.ZipFile(zpath) as z:
    for info in z.infolist():
        target = os.path.join(dest, info.filename)
        os.makedirs(os.path.dirname(target), exist_ok=True)
        with open(target, "wb") as f: f.write(z.read(info))
        mode = (info.external_attr >> 16) & 0o777
        if mode: os.chmod(target, mode)
' "$sdk/kiln-library-check-$version.zip" "$d"
"$d/kiln" library checker --verify-bundle
