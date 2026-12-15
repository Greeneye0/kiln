#!/usr/bin/env bash
# Build consumers independently against the JSON in contracts/. Leave the original payloads for update tests.
set -euo pipefail
here=$(cd "$(dirname "$0")" && pwd)
out=${1:?"usage: pack.sh <new absolute output directory>"}
[[ "$out" == /* && ! -e "$out" ]] || { echo "Use a new absolute output directory" >&2; exit 2; }
mkdir -p "$out"
for name in Shop Loyalty Guild Ledger Dungeon Timetable FerryBoard Market Travel; do
    dotnet build "$here/$name/$name.csproj" -c Release -v quiet -nologo -m:4 -t:KilnPack -p:KilnPackageOutputPath="$out"
    case "$name" in
        Market|Travel)
            reference="$(printf '%s' "$name" | tr '[:upper:]' '[:lower:]').contract.json"
            cmp "$here/contracts/$reference" "$here/$name/obj/Release/net10.0/$reference"
            cp "$here/$name/obj/Release/net10.0/$reference" "$out/"
            page="${reference%.contract.json}.api.md"
            cmp "$here/../../../docs/kiln/modding/libraries/$page" "$here/$name/obj/Release/net10.0/$page"
            cp "$here/$name/obj/Release/net10.0/$page" "$out/"
            ;;
    esac
done
(cd "$out" && sha256sum ./*.kiln > checksums.sha256)
echo "Built independent fixtures in $out"
