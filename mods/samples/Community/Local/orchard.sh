#!/usr/bin/env bash
# SPDX-License-Identifier: MIT
# The consumers and hooks build from their contract pin before Orchard builds.
set -euo pipefail
here=$(cd "$(dirname "$0")" && pwd)
out=${1:?"usage: orchard.sh <new absolute package output directory>"}
[[ "$out" == /* && ! -e "$out" ]] || { echo "Use a new absolute package output directory" >&2; exit 2; }
mkdir -p "$out"
for name in Harvester Fertilizer FrostGuard CiderPress Tally Orchard; do
    dotnet build "$here/$name/$name.csproj" -c Release -v quiet -nologo -m:4 -t:KilnPack -p:KilnPackageOutputPath="$out"
done
source="$here/Orchard/obj/Release/net10.0"
cmp "$here/../contracts/orchard.contract.json" "$source/orchard.contract.json"
cp "$source/orchard.contract.json" "$source/orchard.api.md" "$out/"
python3 -I "$here/selection.py" "$out/libraries.lock.json" server Harvester Fertilizer FrostGuard CiderPress Tally Orchard
(cd "$out" && sha256sum ./*.kiln > checksums.sha256)
echo "Packed local Orchard game-function examples in $out"
