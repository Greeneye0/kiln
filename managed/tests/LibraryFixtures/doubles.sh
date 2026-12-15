#!/usr/bin/env bash
# SPDX-License-Identifier: MIT
# Only the public pin is needed. Never build or load Market in this proof.
set -euo pipefail
here=$(cd "$(dirname "$0")" && pwd)
cd "$here/../../.."
out=${1:?"usage: doubles.sh <new absolute output directory>"}
[[ "$out" == /* && ! -e "$out" ]] || { echo "Use a new absolute output directory" >&2; exit 2; }
mkdir -p "$out/answer" "$out/empty" "$out/old" "$out/refused"
double="$here/MarketDouble/MarketDouble.csproj"
build() { dotnet build "$1" -c Release -v quiet -nologo -m:4 "${@:2}"; }
for variant in answer empty old; do
    empty=false
    version=2.3.1
    [[ "$variant" == empty ]] && empty=true
    [[ "$variant" == old ]] && version=1.9.0
    build "$double" -p:EmptyDouble="$empty" -p:Version="$version"
    generated="$here/MarketDouble/bin/Release/net10.0"
    cp "$generated/MarketDouble.dll" "$generated/kiln.mod.json" "$out/$variant/"
done
if build "$double" -t:KilnPack -p:KilnPackageOutputPath="$out/refused" > "$out/refused.log" 2>&1; then
    echo "A test provider may never be packed" >&2
    exit 1
fi
grep -F 'error KILN043' "$out/refused.log" | head -1 || { cat "$out/refused.log"; exit 1; }
[[ -z "$(ls -A "$out/refused")" ]]
for name in Shop Guild; do
    build "mods/samples/Community/Local/$name/$name.csproj" -t:KilnPack -p:KilnPackageOutputPath="$out"
done
(cd "$out" && sha256sum ./*.kiln > checksums.sha256)
build "$here/DoubleHarness/DoubleHarness.csproj"
dotnet "$here/DoubleHarness/bin/Release/net10.0/DoubleHarness.dll" "$out"
(cd "$out" && sha256sum -c checksums.sha256)
