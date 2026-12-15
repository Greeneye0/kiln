#!/usr/bin/env bash
# SPDX-License-Identifier: MIT
# Pack the local bare-API Wick and CampLights product-query examples in a fresh directory.
set -euo pipefail
here=$(cd "$(dirname "$0")" && pwd)
out=${1:?"usage: pack-blocks.sh <new absolute output directory>"}
[[ "$out" == /* && ! -e "$out" ]] || { echo "Use a new absolute output directory" >&2; exit 2; }
mkdir -p "$out"
for name in Wick CampLights; do
    dotnet build "$here/$name/$name.csproj" -c Release -v quiet -nologo -m:4 \
        -t:KilnPack -p:KilnPackageOutputPath="$out"
done
source="$here/Wick/obj/Release/net10.0"
cmp "$here/../contracts/wick.contract.json" "$source/wick.contract.json"
cmp "$here/../../../../docs/kiln/modding/libraries/wick.api.md" "$source/wick.api.md"
cp "$source/wick.contract.json" "$source/wick.api.md" "$out/"
python3 -I "$here/selection.py" "$out/libraries.lock.json" server Wick CampLights
(cd "$out" && sha256sum ./*.kiln > checksums.sha256)
echo "Packed local Wick and CampLights examples in $out"
