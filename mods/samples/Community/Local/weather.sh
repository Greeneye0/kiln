#!/usr/bin/env bash
# SPDX-License-Identifier: MIT
# The three consumers build from their references before any provider builds.
set -euo pipefail
here=$(cd "$(dirname "$0")" && pwd)
out=${1:?"usage: weather.sh <new absolute package output directory>"}
[[ "$out" == /* && ! -e "$out" ]] || { echo "Use a new absolute output directory" >&2; exit 2; }
mkdir -p "$out"
for name in Almanac Cloudwatch Weatherlog Barometer Skytime; do
    dotnet build "$here/$name/$name.csproj" -c Release -v quiet -nologo -m:4 -t:KilnPack -p:KilnPackageOutputPath="$out"
    case "$name" in
        Weatherlog|Barometer|Skytime)
            source="$here/$name/obj/Release/net10.0"
            id=${name,,}
            cmp "$here/../contracts/$id.contract.json" "$source/$id.contract.json"
            cmp "$here/../../../../docs/kiln/modding/libraries/$id.api.md" "$source/$id.api.md"
            cp "$source/$id.contract.json" "$source/$id.api.md" "$out/"
            ;;
    esac
done
python3 -I "$here/selection.py" "$out/libraries.lock.json" server Almanac Cloudwatch Weatherlog Barometer Skytime
(cd "$out" && sha256sum ./*.kiln > checksums.sha256)
