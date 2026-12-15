#!/usr/bin/env bash
# SPDX-License-Identifier: MIT
# Disposable copies of the host project. Never install a package or run a game.
set -euo pipefail
here=$(cd "$(dirname "$0")" && pwd)
cd "$here/../../../.."
out=${1:?"managed.sh <fresh absolute results directory> [--smoke|--precision]"}
mkdir "$out"
base=e1a133f43bcaa30c1dd9eb788cc51f239dc973da
work=$(mktemp -d "${KILN_OUT:?}/managed-measure.XXXXXX")
trap 'rm -rf -- "$work"' EXIT
export DOTNET_TieredCompilation=0
{
    echo "$base"
    git rev-parse HEAD
    dotnet --info
    echo "Release DOTNET_TieredCompilation=$DOTNET_TieredCompilation"
    grep -m1 'model name' /proc/cpuinfo
    sha256sum "$here"/{managed.sh,measure.py,*Measurements.cs}
} >"$out/machine.txt"
project=managed/tests/Kiln.Host.Tests
dll=$project/bin/Release/net10.0/Kiln.Host.Tests.dll
compile() {
    local root=$work/$1 revision=$2
    mkdir "$root"
    git archive "$revision" | tar -xf - -C "$root"
    cp "$here/LibraryMeasurements.cs" "$root/$project"
    if [[ $1 == candidate ]]; then
        cp "$here/ContributionMeasurements.cs" "$root/$project"
    fi
    dotnet build "$root/$project" -c Release --nologo -v quiet -m:4
    sha256sum "$root/$dll" "$root/${dll%/*}"/Kiln.{Host,Api}.dll >>"$out/machine.txt"
}
compile baseline "$base"
compile candidate HEAD
python3 "$here/measure.py" managed "$out" "$work/baseline/$dll" "$work/candidate/$dll" "${@:2}"
